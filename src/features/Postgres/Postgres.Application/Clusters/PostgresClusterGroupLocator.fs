// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Clusters

open System.Threading
open MongoDB.Driver
open Pole.Features.Core.Multitenancy
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Mongo
open Pole.Features.Postgres.Domain

/// Finds the group of a PostgreSQL cluster the caller can see, for the Mediator's resource-group check. A cluster
/// outside the read scope is reported with NotFound, the feature's own 404. The cluster is also registered under its
/// resource type, so a backup policy can target it as its source.
type PostgresClusterGroupLocator(clusters: IMongoCollection<PostgresCluster>) =
    static member NotFound =
        ResourceNotFoundProblem("postgres.not-found", "PostgreSQL cluster not found", "clusterId")

    static member Named =
        NamedResourceType(
            PostgresResourceDeployment.ResourceType.Value,
            PostgresPermissions.Read,
            PostgresPermissions.Write,
            "PostgresCluster"
        )

    interface IResourceGroupLocator<PostgresCluster> with
        member _.LocateAsync(scope: TenantReadScope, resourceId: string, cancellationToken: CancellationToken) =
            clusters
                .Find(PostgresFilters.visibleById scope resourceId)
                .Project(fun cluster -> cluster.ResourceGroupId)
                .FirstOrDefaultAsync(cancellationToken)

    interface IResourceNameLocator<PostgresCluster> with
        member _.LocateByNameAsync(scope: TenantReadScope, name: string, cancellationToken: CancellationToken) =
            clusters
                .Find(PostgresFilters.visibleByName scope name)
                .Project(fun cluster -> LocatedResource(cluster.Id, cluster.ResourceGroupId))
                .FirstOrDefaultAsync(cancellationToken)
