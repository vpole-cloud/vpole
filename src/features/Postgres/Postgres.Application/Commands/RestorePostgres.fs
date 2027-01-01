// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Commands

open System
open System.Collections.Immutable
open Pole.Actors
open Pole.Features.Core.Multitenancy
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Domain
open Pole.Features.Quotas.Contracts
open Pole.Features.ResourceConnections.Contracts
open Pole.Features.ResourceDeployments.Contracts
open Pole.Mediator

[<RequiresTenantPermission(PostgresPermissions.Write)>]
type RestorePostgres =
    { TenantId: string
      Name: string
      ExpectedVersions: ImmutableHashSet<ResourceVersion> option }

    interface IMediatorRequest<PostgresCommandOutcome>

    interface ITenantOperation with
        member this.TenantId = this.TenantId

    interface ITenantResourceByNameOperation<PostgresCluster> with
        member this.ResourceName = this.Name

type RestorePostgresHandler
    (
        authorizedNames: AuthorizedNames,
        actors: IActorContext,
        loadCluster: LoadPostgresClusterByName,
        reloadCluster: ReloadPostgresCluster,
        loadSinglePlacement: LoadSinglePlacement,
        provisioning: PostgresProvisioning,
        restoreConnections: RestoreConnectionsForResource,
        transaction: PostgresCommandTransaction,
        clock: TimeProvider
    ) =

    /// The cluster is stored as active before this, so its connections find its endpoint.
    let withConnections (restored: PlacedPostgres) session ct =
        task {
            let cluster = restored.Cluster

            let! outcome =
                restoreConnections.Invoke(
                    RestoreConnectionsForResourceRequest(
                        cluster.TenantId,
                        PostgresResourceDeployment.ResourceType,
                        cluster.Id
                    ),
                    session,
                    ct
                )

            return
                match outcome.Value with
                | :? LostResourceConnections as lost ->
                    Ok
                        { restored with
                            AuditEntry = Some(PostgresAudit.entry cluster PostgresAudit.Restored [])
                            LostConnections = Some lost }
                | :? ResourceConnectionCascadeConflict -> Error(PostgresCommandChanges.refusal None cluster.Id)
                | _ -> invalidOp "Unsupported outcome of the restored connections."
        }

    let restore (command: RestorePostgres) (read: PostgresCluster) placement session ct =
        task {
            match! reloadCluster.Invoke(read, session, ct) with
            | None -> return Error(PostgresCommandChanges.refusal command.ExpectedVersions read.Id)
            | Some current ->
                // The deadline can pass while the transaction waits or is repeated.
                let now = clock.GetUtcNow().UtcDateTime

                if not (current.IsRestorable now) then
                    return Error(PostgresCommandError.RestoreUnavailable current.Id)
                else
                    match! provisioning.RestoreAsync(current, PostgresApplyTarget.keep placement, now, session, ct) with
                    | Error error -> return Error error
                    | Ok restored -> return! withConnections restored session ct
        }

    let attempt (command: RestorePostgres) ct =
        task {
            let expectedId = authorizedNames.IdOf(command, actors.Current)

            match! loadCluster.Invoke(command.TenantId, command.Name, ct) with
            | None -> return PostgresCommandRefused(PostgresCommandError.NameNotFound command.Name)
            | Some cluster when cluster.Id <> expectedId ->
                return PostgresCommandRefused(PostgresCommandError.NameNotFound command.Name)
            | Some cluster when PostgresCommandChanges.isStale command.ExpectedVersions cluster ->
                return PostgresCommandRefused(PostgresCommandError.RevisionChanged cluster.Id)
            | Some cluster when not (cluster.IsRestorable(clock.GetUtcNow().UtcDateTime)) ->
                return PostgresCommandRefused(PostgresCommandError.RestoreUnavailable cluster.Id)
            | Some cluster ->
                let! placement =
                    loadSinglePlacement.Invoke(
                        ResourceDeploymentPlanningRequest(
                            cluster.TenantId,
                            PostgresResourceDeployment.ResourceType,
                            cluster.Id
                        ),
                        ct
                    )

                if isNull placement then
                    return
                        PostgresCommandRefused(
                            PostgresCommandError.Placement(
                                ResourceDeploymentMutationError(ResourceDeploymentPlacementUnavailable cluster.Id)
                            )
                        )
                else
                    let running =
                        PostgresQuotaInput.create
                            placement.Compute.Requests.CpuMillis
                            placement.Compute.Requests.MemoryMi
                            (int64 cluster.Spec.Storage)
                            (int64 cluster.Spec.Instances)

                    return!
                        transaction.RunAsync(
                            { Cluster = cluster
                              Mutation =
                                UpdateQuotaMutation<PostgresQuotaInput>(PostgresQuotaInput.stopped running, running) },
                            restore command cluster placement,
                            ct
                        )
        }

    interface IMediatorOutcomeHandler<RestorePostgres, PostgresCommandOutcome> with
        member _.HandleAsync(command, ct) = PostgresPlacementRetry.run (attempt command) ct
