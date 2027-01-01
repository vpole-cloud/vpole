// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Mongo

open System
open MongoDB.Driver
open Pole.Database
open Pole.Features.Core.Multitenancy
open Pole.Features.Postgres.Domain

[<RequireQualifiedAccess>]
module PostgresFilters =
    let private clusters = Builders<PostgresCluster>.Filter

    let visibleToTenant (tenantId: string) : FilterDefinition<PostgresCluster> = clusters.ForTenant tenantId

    let byId tenantId clusterId : FilterDefinition<PostgresCluster> =
        clusters.And(visibleToTenant tenantId, clusters.Eq((fun (cluster: PostgresCluster) -> cluster.Id), clusterId))

    /// A cluster the caller can see: within the read scope's tenant and groups.
    let visibleById (scope: TenantReadScope) clusterId : FilterDefinition<PostgresCluster> =
        clusters.And(clusters.ForReadScope scope, clusters.Eq((fun (cluster: PostgresCluster) -> cluster.Id), clusterId))

    let visibleByName (scope: TenantReadScope) name : FilterDefinition<PostgresCluster> =
        clusters.And(clusters.ForReadScope scope, clusters.Eq((fun (cluster: PostgresCluster) -> cluster.Name), name))

    let byIds
        tenantId
        (clusterIds: System.Collections.Generic.IReadOnlyCollection<string>)
        : FilterDefinition<PostgresCluster> =
        clusters.And(visibleToTenant tenantId, clusters.In((fun (cluster: PostgresCluster) -> cluster.Id), clusterIds))

    let byName tenantId name : FilterDefinition<PostgresCluster> =
        clusters.And(visibleToTenant tenantId, clusters.Eq((fun (cluster: PostgresCluster) -> cluster.Name), name))

    let atBusinessRevision (cluster: PostgresCluster) : FilterDefinition<PostgresCluster> =
        clusters.And(
            byId cluster.TenantId cluster.Id,
            clusters.Eq((fun (candidate: PostgresCluster) -> candidate.Revision), cluster.Revision)
        )

    let atRevision (cluster: PostgresCluster) : FilterDefinition<PostgresCluster> =
        clusters.And(
            atBusinessRevision cluster,
            clusters.Eq((fun (candidate: PostgresCluster) -> candidate.PlanningFence), cluster.PlanningFence)
        )

    let activeAtRevision (cluster: PostgresCluster) : FilterDefinition<PostgresCluster> =
        clusters.And(
            atRevision cluster,
            clusters.OfType<PostgresClusterLifecycle, ActivePostgresClusterLifecycle>(fun candidate ->
                candidate.Lifecycle)
        )

    let purgingById tenantId clusterId : FilterDefinition<PostgresCluster> =
        clusters.And(
            byId tenantId clusterId,
            clusters.OfType<PostgresClusterLifecycle, PurgingPostgresClusterLifecycle>(fun candidate ->
                candidate.Lifecycle)
        )

    /// Deleted clusters of all tenants whose deadline has passed and whose erasure has not started.
    let purgeDue (nowUtc: DateTime) (afterId: string option) : FilterDefinition<PostgresCluster> =
        let due =
            clusters.And(
                clusters.OfType<PostgresClusterLifecycle, DeletingPostgresClusterLifecycle>(fun candidate ->
                    candidate.Lifecycle),
                clusters.Lte(
                    StringFieldDefinition<PostgresCluster, DateTime>(
                        $"{nameof Unchecked.defaultof<PostgresCluster>.Lifecycle}.{nameof Unchecked.defaultof<DeletingPostgresClusterLifecycle>.DeletionDeadlineUtc}"
                    ),
                    nowUtc
                )
            )

        match afterId with
        | None -> due
        | Some id -> clusters.And(due, clusters.Gt((fun (candidate: PostgresCluster) -> candidate.Id), id))

    /// Deleted clusters of all tenants that are kept and whose erasure has not started.
    let deleting (afterId: string option) : FilterDefinition<PostgresCluster> =
        let deleting =
            clusters.OfType<PostgresClusterLifecycle, DeletingPostgresClusterLifecycle>(fun candidate ->
                candidate.Lifecycle)

        match afterId with
        | None -> deleting
        | Some id -> clusters.And(deleting, clusters.Gt((fun (candidate: PostgresCluster) -> candidate.Id), id))

    /// Synchronous high-availability clusters the caller can see, as managed-database candidates.
    let synchronousHa (scope: TenantReadScope) =
        clusters.And(
            clusters.ForReadScope scope,
            clusters.Eq((fun (item: PostgresCluster) -> item.Spec.ReplicationMode), PostgresReplicationMode.SynchronousHa),
            clusters.Gte((fun (item: PostgresCluster) -> item.Spec.Instances), 3),
            clusters.OfType<PostgresClusterLifecycle, ActivePostgresClusterLifecycle>(fun item -> item.Lifecycle),
            clusters.Not(clusters.OfType<PostgresProvisioningState, PreparedPostgresProvisioning>(fun item -> item.Provisioning)))

    let forList (scope: TenantReadScope) : FilterDefinition<PostgresCluster> = clusters.ForReadScope scope


[<RequireQualifiedAccess>]
module PostgresDatabaseFilters =
    let private claims = Builders<PostgresManagedDatabase>.Filter

    let owner (tenantId: string) resourceType resourceId =
        claims.And(
            claims.ForTenant tenantId,
            claims.Eq((fun (item: PostgresManagedDatabase) -> item.Owner.ResourceType), resourceType),
            claims.Eq((fun (item: PostgresManagedDatabase) -> item.Owner.ResourceId), resourceId))

    let identity (tenantId: string) id =
        claims.And(claims.ForTenant tenantId, claims.Eq((fun (item: PostgresManagedDatabase) -> item.Id), id))

    let atRevision (claim: PostgresManagedDatabase) =
        claims.And(identity claim.TenantId claim.Id,
            claims.Eq((fun (item: PostgresManagedDatabase) -> item.Revision), claim.Revision))

    let liveForCluster (tenantId: string) clusterId =
        claims.And(claims.ForTenant tenantId,
            claims.Eq((fun (item: PostgresManagedDatabase) -> item.ClusterId), clusterId),
            claims.Not(claims.OfType<PostgresManagedDatabaseState, PurgedPostgresManagedDatabase>(fun item -> item.State)))

    let recoveryCandidates after =
        match after with
        | None -> claims.Empty
        | Some id -> claims.Gt((fun (item: PostgresManagedDatabase) -> item.Id), id)
