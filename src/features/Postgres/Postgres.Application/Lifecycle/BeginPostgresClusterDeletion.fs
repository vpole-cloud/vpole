// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Lifecycle

open System
open System.Threading
open System.Threading.Tasks
open MongoDB.Driver
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Mongo
open Pole.Features.Postgres.Application.ManagedDatabases
open Pole.Features.Postgres.Domain
open Pole.Features.GitOps.Contracts
open Pole.Features.GitOps.Primitives
open Pole.Features.Outbox.Contracts
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Application.Common
open Pole.Features.ResourceGroups.Contracts
open Pole.Features.ResourceConnections.Contracts
open Pole.Features.Secrets.Contracts

type PostgresClusterDeletionConflict =
    { ClusterId: string
      Reason: PostgresMutationConflictReason }

type BeginPostgresClusterDeletionRequest =
    { Current: PostgresCluster
      Replacement: PostgresCluster
      ReviewedConnections: System.Collections.Generic.IReadOnlyList<ResourceConnectionPlanningVersion> }

type BeginPostgresClusterDeletion =
    delegate of
        request: BeginPostgresClusterDeletionRequest *
        session: IClientSessionHandle *
        cancellationToken: CancellationToken ->
            Task<PostgresOutcome<unit, PostgresClusterDeletionConflict>>

type MongoBeginPostgresClusterDeletion
    (
        clusters: IMongoCollection<PostgresCluster>,
        fenceRegisteredResource: FenceRegisteredResource,
        cascadeConnections: CascadeConnectionsForResourceDeletion,
        git: IGitOwnership,
        ensureBindingsRemovable: EnsureConsumerSecretBindingRemoval,
        databaseGuard: PostgresManagedDatabaseGuard,
        recordRetention: RecordResourceRetention,
        storeOutboxWrites: StoreOutboxWrites
    ) =
    let revisionConflict clusterId : PostgresOutcome<unit, PostgresClusterDeletionConflict> =
        PostgresError
            { ClusterId = clusterId
              Reason = PostgresMutationConflictReason.ExpectedRevisionConflict }

    member _.InvokeAsync(request: BeginPostgresClusterDeletionRequest, session, cancellationToken: CancellationToken) =
        task {
            let current = request.Current
            let replacement = request.Replacement
            PostgresPersistenceGuards.transaction session "PostgreSQL deletion start"
            let keptUntil = PostgresPersistenceGuards.deletionTransition current replacement

            let! hasDependencies =
                databaseGuard.HasLiveDependenciesAsync(current.TenantId, current.Id, session, cancellationToken)

            let! authorized =
                git.AllowsRemovalAsync(
                    GitOwnedResourceRequest(current.TenantId, PostgresClusterKind.Name, current.Id),
                    session,
                    cancellationToken
                )

            if hasDependencies then
                return PostgresError { ClusterId = current.Id; Reason = PostgresMutationConflictReason.ManagedDatabaseDependency }
            elif not authorized then
                return
                    PostgresError
                        { ClusterId = current.Id
                          Reason = PostgresMutationConflictReason.GitOwnedConfiguration }
            else
                let! bindings =
                    ensureBindingsRemovable.Invoke(
                        EnsureConsumerSecretBindingRemovalRequest(
                            current.TenantId,
                            PostgresResourceDeployment.ResourceType,
                            current.Id
                        ),
                        session,
                        cancellationToken
                    )

                if bindings.Value :? ConsumerSecretBindingsRequireRemoval then
                    return
                        PostgresError
                            { ClusterId = current.Id
                              Reason = PostgresMutationConflictReason.SecretBindingsRequireRemoval }
                elif bindings.Value :? ConsumerSecretBindingDeletionChanged then
                    return revisionConflict current.Id
                else
                    let! registration =
                        fenceRegisteredResource.Invoke(
                            FenceRegisteredResourceRequest(
                                current.TenantId,
                                PostgresResourceDeployment.ResourceType,
                                current.Id
                            ),
                            session,
                            cancellationToken
                        )

                    if isNull (box registration) then
                        return revisionConflict current.Id
                    else
                        let! cascade =
                            cascadeConnections.Invoke(
                                CascadeConnectionsForResourceDeletionRequest(
                                    current.TenantId,
                                    PostgresResourceDeployment.ResourceType,
                                    current.Id,
                                    request.ReviewedConnections,
                                    keptUntil
                                ),
                                session,
                                cancellationToken
                            )

                        let onCascaded =
                            Func<
                                ResourceConnectionsCascaded,
                                Task<PostgresOutcome<unit, PostgresClusterDeletionConflict>>
                             >
                                (fun _ ->
                                    task {
                                        let! persisted =
                                            clusters.ReplaceOneAsync(
                                                session,
                                                PostgresFilters.activeAtRevision current,
                                                replacement,
                                                cancellationToken = cancellationToken
                                            )

                                        if persisted.ModifiedCount <> 1L then
                                            return revisionConflict current.Id
                                        else
                                            do!
                                                recordRetention.Invoke(
                                                    RecordResourceRetentionRequest(
                                                        current.TenantId,
                                                        PostgresResourceDeployment.ResourceType,
                                                        current.Id,
                                                        keptUntil
                                                    ),
                                                    session,
                                                    cancellationToken
                                                )

                                            // A placement that still waits for its namespace publishes nothing on a stop.
                                            do!
                                                storeOutboxWrites.Invoke(
                                                    session,
                                                    [| OutboxWrite.Create(
                                                           PostgresClusterEvents.updated current replacement
                                                       ) |],
                                                    cancellationToken
                                                )

                                            return PostgresSuccess()
                                    })

                        let onConflict =
                            Func<
                                ResourceConnectionCascadeConflict,
                                Task<PostgresOutcome<unit, PostgresClusterDeletionConflict>>
                             >
                                (fun _ -> Task.FromResult(revisionConflict current.Id))

                        return!
                            CascadeConnectionsForResourceDeletionOutcomeExtensions.Match(
                                cascade,
                                onCascaded,
                                onConflict
                            )
        }
