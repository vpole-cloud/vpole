// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Commands

open System
open System.Collections.Immutable
open MongoDB.Driver
open Pole.Actors
open Pole.Features.Core.Multitenancy
open Pole.Features.GitOps.Contracts
open Pole.Features.Outbox.Contracts
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Lifecycle
open Pole.Features.Postgres.Application.Mongo
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.ResourceGroups.Contracts
open Pole.Mediator

/// Ends the time in which a deleted cluster can be restored. The retention job then erases it.
[<RequiresTenantPermission(PostgresPermissions.Delete)>]
type ErasePostgres =
    { TenantId: string
      Name: string
      ExpectedVersions: ImmutableHashSet<ResourceVersion> option }

    interface IMediatorRequest<PostgresCommandOutcome>

    interface ITenantOperation with
        member this.TenantId = this.TenantId

    interface ITenantResourceByNameOperation<PostgresCluster> with
        member this.ResourceName = this.Name

type ErasePostgresHandler
    (
        authorizedNames: AuthorizedNames,
        actors: IActorContext,
        clusters: IMongoCollection<PostgresCluster>,
        loadCluster: LoadPostgresClusterByName,
        reloadCluster: ReloadPostgresCluster,
        loadPlacement: LoadResourceDeployment,
        recordRetention: RecordResourceRetention,
        storeOutboxWrites: StoreOutboxWrites,
        cleanupProofs: IGitLifecycleCleanupProofRecorder,
        transaction: PostgresCommandTransaction,
        clock: TimeProvider
    ) =

    let erase (command: ErasePostgres) (current: PostgresCluster) placement now session ct =
        task {
            // Git may still own the cluster that it removed. An erasure changes nothing that Git declares, and the run
            // that removed the cluster waits for exactly this end.
            let erased = current.EraseNow now

            let! replaced =
                clusters.ReplaceOneAsync(
                    session,
                    PostgresFilters.atRevision current,
                    erased,
                    cancellationToken = ct
                )

            if replaced.ModifiedCount <> 1L then
                return Error(PostgresCommandChanges.refusal command.ExpectedVersions current.Id)
            else
                do! PostgresCleanupProofs.recordDeletionStep cleanupProofs current erased session ct

                do!
                    recordRetention.Invoke(
                        RecordResourceRetentionRequest(
                            erased.TenantId,
                            PostgresResourceDeployment.ResourceType,
                            erased.Id,
                            now
                        ),
                        session,
                        ct
                    )

                do!
                    storeOutboxWrites.Invoke(
                        session,
                        [| OutboxWrite.Create(PostgresClusterEvents.updated current erased) |],
                        ct
                    )

                return
                    Ok
                        { Cluster = erased
                          Placement = placement
                          AuditEntry = Some(PostgresAudit.entry erased PostgresAudit.ErasureRequested [])
                          Changed = true
                          LostConnections = None }
        }

    let write (command: ErasePostgres) (read: PostgresCluster) session ct =
        task {
            match! reloadCluster.Invoke(read, session, ct) with
            | None -> return Error(PostgresCommandChanges.refusal command.ExpectedVersions read.Id)
            | Some current ->
                let! placement =
                    loadPlacement.Invoke(
                        LoadResourceDeploymentRequest(
                            current.TenantId,
                            PostgresResourceDeployment.ResourceType,
                            current.Id
                        ),
                        ct
                    )

                let now = clock.GetUtcNow().UtcDateTime

                if isNull placement then
                    return Error(PostgresCommandError.DeletionPlacementMissing current.Id)
                elif current.IsBeingErased now then
                    return
                        Ok
                            { Cluster = current
                              Placement = placement
                              AuditEntry = None
                              Changed = false
                              LostConnections = None }
                elif not (current.IsRestorable now) then
                    return Error(PostgresCommandError.EraseUnavailable current.Id)
                else
                    return! erase command current placement now session ct
        }

    interface IMediatorOutcomeHandler<ErasePostgres, PostgresCommandOutcome> with
        member _.HandleAsync(command, ct) =
            task {
                let expectedId = authorizedNames.IdOf(command, actors.Current)

                match! loadCluster.Invoke(command.TenantId, command.Name, ct) with
                | None -> return PostgresCommandRefused(PostgresCommandError.NameNotFound command.Name)
                | Some cluster when cluster.Id <> expectedId ->
                    return PostgresCommandRefused(PostgresCommandError.NameNotFound command.Name)
                | Some cluster when PostgresCommandChanges.isStale command.ExpectedVersions cluster ->
                    return PostgresCommandRefused(PostgresCommandError.RevisionChanged cluster.Id)
                | Some cluster -> return! transaction.RunAsync(cluster, write command cluster, ct)
            }
