// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Lifecycle

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open MongoDB.Driver
open Pole.Database
open Pole.Features.Audit.Contracts
open Pole.Features.Outbox.Contracts
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Mongo
open Pole.Features.Postgres.Application.ManagedDatabases
open Pole.Features.Postgres.Domain
open Pole.Features.Quotas.Contracts
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.ResourceGroups.Contracts
open Pole.Features.Secrets.Contracts
open Pole.Features.Postgres.Application.Credentials

type PostgresClusterDeletionFinalizationError =
    | PostgresClusterDeletionFinalizationConflict of clusterId: string
    | PostgresClusterDeletionDeploymentPurgeConflict of ResourceDeploymentFinalizationConflict
    | PostgresClusterDeletionRegistrationConflict of ResourceRegistrationMutationError
    | PostgresClusterDeletionSecretConflict of PostgresCredentialError

type FinalizePostgresClusterDeletion =
    delegate of
        tenantId: string * clusterId: string * cancellationToken: CancellationToken ->
            Task<PostgresOutcome<unit, PostgresClusterDeletionFinalizationError>>

type MongoFinalizePostgresClusterDeletion
    (
        clusters: IMongoCollection<PostgresCluster>,
        releaseSecret: ReleaseManagedSecret,
        getDeploymentReadiness: GetResourceDeploymentFinalizationReadiness,
        purgeDeployments: PurgeDeletedResourceDeployments,
        resourceRegistrar: IResourceRegistrar,
        runMongoTransaction: RunMongoOutcomeTransaction<PostgresOutcome<unit, PostgresClusterDeletionFinalizationError>>,
        quotaRelease: IQuotaUsageRelease,
        appendAuditRecord: AppendTenantAuditRecord,
        storeOutboxWrites: StoreOutboxWrites,
        databaseGuard: PostgresManagedDatabaseGuard
    ) =

    member _.InvokeAsync(tenantId, clusterId, cancellationToken: CancellationToken) =
        runMongoTransaction.Invoke(
            Func<
                MongoTransactionContext<PostgresOutcome<unit, PostgresClusterDeletionFinalizationError>>,
                CancellationToken,
                Task<MongoTransactionDecision<PostgresOutcome<unit, PostgresClusterDeletionFinalizationError>>>
             >
                (fun transaction transactionCancellationToken ->
                    task {
                        PostgresPersistenceGuards.identity tenantId clusterId
                        let clusterFilter = PostgresFilters.purgingById tenantId clusterId

                        let! cluster =
                            clusters
                                .Find(transaction.Session, clusterFilter)
                                .FirstOrDefaultAsync(transactionCancellationToken)

                        let! hasDependencies =
                            databaseGuard.HasLiveDependenciesAsync(tenantId, clusterId, transaction.Session, transactionCancellationToken)
                        if hasDependencies then
                            return transaction.Abort(PostgresError(PostgresClusterDeletionFinalizationConflict clusterId))
                        elif isNull (box cluster) then
                            return transaction.Commit(PostgresSuccess())
                        else
                            let! readiness =
                                getDeploymentReadiness.Invoke(
                                    GetResourceDeploymentFinalizationReadinessRequest(
                                        tenantId,
                                        PostgresResourceDeployment.ResourceType,
                                        clusterId
                                    ),
                                    transaction.Session,
                                    transactionCancellationToken
                                )

                            if readiness <> ResourceDeploymentFinalizationReadiness.Ready then
                                return transaction.Commit(PostgresSuccess())
                            else
                                let! released =
                                    releaseSecret.Invoke(
                                        ReleaseManagedSecretRequest(tenantId, PostgresManagedSecret.owner clusterId),
                                        transaction.Session,
                                        transactionCancellationToken
                                    )

                                match released.Value with
                                | :? ManagedSecretFailure as error ->
                                    return
                                        transaction.Abort(
                                            PostgresError(
                                                PostgresClusterDeletionSecretConflict(
                                                    PostgresCredentialErrors.fromManaged clusterId error
                                                )
                                            )
                                        )
                                | :? ManagedSecretMutationSucceeded ->
                                    let! deleted =
                                        clusters.DeleteOneAsync(
                                            transaction.Session,
                                            PostgresFilters.atRevision cluster,
                                            cancellationToken = transactionCancellationToken
                                        )

                                    if deleted.DeletedCount <> 1L then
                                        return
                                            transaction.Abort(
                                                PostgresError(PostgresClusterDeletionFinalizationConflict clusterId)
                                            )
                                    else
                                        let! registrationResult =
                                            resourceRegistrar.UnregisterAsync(
                                                UnregisterResourceRequest(
                                                    tenantId,
                                                    cluster.ResourceGroupId,
                                                    PostgresResourceDeployment.ResourceType,
                                                    clusterId
                                                ),
                                                transaction.Session,
                                                transactionCancellationToken
                                            )

                                        match TypedResultInterop.resourceUnregistration registrationResult with
                                        | Error error ->
                                            return
                                                transaction.Abort(
                                                    PostgresError(PostgresClusterDeletionRegistrationConflict error)
                                                )
                                        | Ok _ ->
                                            let! purged =
                                                purgeDeployments.Invoke(
                                                    PurgeDeletedResourceDeploymentsRequest(
                                                        tenantId,
                                                        PostgresResourceDeployment.ResourceType,
                                                        clusterId
                                                    ),
                                                    transaction.Session,
                                                    transactionCancellationToken
                                                )

                                            match purged.Value with
                                            | :? ResourceDeploymentsPurged ->
                                                // The deletion released everything else.
                                                do!
                                                    quotaRelease.ReleaseAsync(
                                                        ReleaseQuotaUsageRequest<PostgresQuotaInput>(
                                                            tenantId,
                                                            PostgresQuotaInput.stoppedStorage
                                                                (int64 cluster.Spec.Storage)
                                                                (int64 cluster.Spec.Instances)
                                                        ),
                                                        transaction.Session,
                                                        transactionCancellationToken
                                                    )

                                                do!
                                                    appendAuditRecord.Invoke(
                                                        PostgresAudit.purgedRecord cluster,
                                                        transaction.Session,
                                                        transactionCancellationToken
                                                    )

                                                let writes: IReadOnlyCollection<OutboxWrite> =
                                                    [| OutboxWrite.Create(PostgresClusterEvents.deleted cluster) |]

                                                do!
                                                    storeOutboxWrites.Invoke(
                                                        transaction.Session,
                                                        writes,
                                                        transactionCancellationToken
                                                    )

                                                return transaction.Commit(PostgresSuccess())
                                            | :? ResourceDeploymentFinalizationConflict as purgeConflict ->
                                                return
                                                    transaction.Abort(
                                                        PostgresError(
                                                            PostgresClusterDeletionDeploymentPurgeConflict
                                                                purgeConflict
                                                        )
                                                    )
                                            | value ->
                                                return
                                                    invalidOp $"Unexpected resource deployment purge outcome: {value}"
                                | _ -> return invalidOp "Unexpected managed Secret release outcome."
                    }),
            cancellationToken
        )
