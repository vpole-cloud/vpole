// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Lifecycle

open System
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open MongoDB.Driver
open Pole.Database
open Pole.Features.GitOps.Contracts
open Pole.Features.Outbox.Contracts
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Mongo
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceConnections.Contracts
open Pole.Features.ResourceDeployments.Contracts

/// Begins the erasure of deleted clusters whose deadline has passed. FinalizePostgresClusterDeletion ends it, when
/// Kubernetes has accepted the deletion of the cluster. Its operator then deletes the volumes.
type PostgresRetentionJob
    (
        clusters: IMongoCollection<PostgresCluster>,
        transactions: MongoRunTransaction,
        loadPlacement: LoadResourceDeployment,
        deletePlacement: RequestExactResourceDeploymentDeletion,
        cascadeConnections: CascadeConnectionsForResourceDeletion,
        storeOutboxWrites: StoreOutboxWrites,
        cleanupProofs: IGitLifecycleCleanupProofRecorder,
        clock: TimeProvider,
        logger: ILogger<PostgresRetentionJob>
    ) =
    let pageSize = 100

    let requestDeletion (purging: PostgresCluster) (session: IClientSessionHandle) ct =
        task {
            let! placement =
                loadPlacement.Invoke(
                    LoadResourceDeploymentRequest(purging.TenantId, PostgresResourceDeployment.ResourceType, purging.Id),
                    ct
                )

            if isNull placement then
                return false
            else
                // The removal gets a newer generation than every stop and apply, so it runs after them.
                let! deleted =
                    deletePlacement.Invoke(
                        ResourceDeploymentExactMutationRequest(
                            purging.TenantId,
                            PostgresResourceDeployment.ResourceType,
                            purging.Id,
                            placement.DeploymentId,
                            placement.DeploymentRevision,
                            placement.Compute.Profile,
                            ResourceRevision = purging.Revision
                        ),
                        session,
                        ct
                    )

                return not (deleted.Value :? ResourceDeploymentMutationError)
        }

    /// False when the cluster changed meanwhile. Nothing is stored then.
    let beginPurge (cluster: PostgresCluster) ct =
        transactions.InvokeOutcomeAsync<bool>(
            (fun transaction token ->
                task {
                    let purging = cluster.BeginPurge(clock.GetUtcNow().UtcDateTime)

                    let! replaced =
                        clusters.ReplaceOneAsync(
                            transaction.Session,
                            PostgresFilters.atRevision cluster,
                            purging,
                            cancellationToken = token
                        )

                    if replaced.ModifiedCount <> 1L then
                        return transaction.Abort false
                    else
                        // The cluster cannot be restored any more, so its suspended connections release their names. This
                        // comes before the removal of the placement, which an active connection would refuse.
                        let! cascade =
                            cascadeConnections.Invoke(
                                CascadeConnectionsForResourceDeletionRequest(
                                    cluster.TenantId,
                                    PostgresResourceDeployment.ResourceType,
                                    cluster.Id
                                ),
                                transaction.Session,
                                token
                            )

                        if cascade.Value :? ResourceConnectionCascadeConflict then
                            return transaction.Abort false
                        else
                            let! requested = requestDeletion purging transaction.Session token

                            if not requested then
                                return transaction.Abort false
                            else
                                do!
                                    PostgresCleanupProofs.recordDeletionStep
                                        cleanupProofs
                                        cluster
                                        purging
                                        transaction.Session
                                        token

                                do!
                                    storeOutboxWrites.Invoke(
                                        transaction.Session,
                                        [| OutboxWrite.Create(PostgresClusterEvents.updated cluster purging) |],
                                        token
                                    )

                                return transaction.Commit true
                }),
            ct
        )

    /// One cluster that cannot be erased must not stop the others. The next run tries it again.
    let isolated (cluster: PostgresCluster) (ct: CancellationToken) =
        task {
            try
                let! started = beginPurge cluster ct

                if not started then
                    logger.LogInformation(
                        "PostgreSQL {ClusterId} of tenant {TenantId} changed while its erasure started; the next run tries again",
                        cluster.Id,
                        cluster.TenantId
                    )
            with error when not ct.IsCancellationRequested ->
                logger.LogError(
                    error,
                    "The erasure of PostgreSQL {ClusterId} of tenant {TenantId} could not start",
                    cluster.Id,
                    cluster.TenantId
                )
        }

    member _.ProcessAsync(ct: CancellationToken) : Task =
        task {
            let now = clock.GetUtcNow().UtcDateTime
            let mutable after = None
            let mutable more = true

            // Background discovery intentionally spans tenants; each mutation uses the persisted tenant.
            while more do
                let! page =
                    clusters
                        .Find(PostgresFilters.purgeDue now after)
                        .SortBy(fun cluster -> cluster.Id)
                        .Limit(pageSize)
                        .ToListAsync(ct)

                for cluster in page do
                    do! isolated cluster ct

                more <- page.Count = pageSize

                if page.Count > 0 then
                    after <- Some page[page.Count - 1].Id
        }
