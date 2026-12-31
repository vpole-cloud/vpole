// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Commands

open System
open System.Collections.Generic
open System.Collections.Immutable
open FluentValidation
open Microsoft.Extensions.Options
open Pole.Actors
open Pole.Features.Core.Multitenancy
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Lifecycle
open Pole.Features.Postgres.Application.ManagedDatabases
open Pole.Features.Postgres.Domain
open Pole.Features.Quotas.Contracts
open Pole.Features.ResourceConnections.Contracts
open Pole.Features.ResourceDeployments.Contracts
open Pole.Mediator
open Pole.Retention

type AcceptedPostgresRemoval =
    { ClusterId: string
      Connections: IReadOnlyList<ResourceConnectionPlanningVersion> }

/// Stops a cluster and keeps its volumes until the deletion deadline. Until then it can be restored.
[<RequiresTenantPermission(PostgresPermissions.Delete)>]
type DeletePostgres =
    { TenantId: string
      Name: string
      ExpectedVersions: ImmutableHashSet<ResourceVersion> option
      ConfirmedConnections: string option
      Accepted: AcceptedPostgresRemoval option }

    interface IMediatorRequest<PostgresCommandOutcome>

    interface ITenantOperation with
        member this.TenantId = this.TenantId

    interface ITenantResourceCommand with
        member _.ResourceKind = PostgresClusterKind.Name
        member this.ResourceName = this.Name
        member _.Effect = ResourceCommandEffect.Remove

    interface ITenantResourceByNameOperation<PostgresCluster> with
        member this.ResourceName = this.Name

type DeletePostgresValidator() as this =
    inherit AbstractValidator<DeletePostgres>()

    do
        this
            .RuleFor(fun command -> Option.toObj command.ConfirmedConnections)
            .MaximumLength(100)
            .OverridePropertyName("ConfirmedConnections")
        |> ignore

type DeletePostgresHandler
    (
        authorizedNames: AuthorizedNames,
        actors: IActorContext,
        loadCluster: LoadPostgresClusterByName,
        reloadCluster: ReloadPostgresCluster,
        loadPlacement: LoadResourceDeployment,
        loadSinglePlacement: LoadSinglePlacement,
        loadConfirmation: LoadResourceDeletionConfirmation,
        beginDeletion: BeginPostgresClusterDeletion,
        describeOwners: DescribePostgresManagedDatabaseOwners,
        provisioning: PostgresProvisioning,
        transaction: PostgresCommandTransaction,
        settings: IOptions<DeletedResourceSettings>,
        clock: TimeProvider
    ) =

    let placementOf (cluster: PostgresCluster) ct =
        task {
            let! placement =
                loadPlacement.Invoke(
                    LoadResourceDeploymentRequest(
                        cluster.TenantId,
                        PostgresResourceDeployment.ResourceType,
                        cluster.Id
                    ),
                    ct
                )

            return
                if isNull placement then
                    Error(PostgresCommandError.DeletionPlacementMissing cluster.Id)
                else
                    Ok placement
        }

    let repeated (cluster: PostgresCluster) ct =
        task {
            match! placementOf cluster ct with
            | Error error -> return PostgresCommandRefused error
            | Ok placement ->
                return!
                    transaction.RunUnchangedAsync(
                        { Cluster = cluster
                          Placement = placement
                          AuditEntry = None
                          Changed = false
                          LostConnections = None },
                        ct
                    )
        }

    /// Git reviewed the exact connections in its plan. A user confirms the list that the console showed.
    let confirmed (command: DeletePostgres) (cluster: PostgresCluster) session ct =
        task {
            if command.Accepted.IsSome then
                return true
            else
                let! expected =
                    loadConfirmation.Invoke(
                        ResourceDeletionConnectionsRequest(
                            cluster.TenantId,
                            PostgresResourceDeployment.ResourceType,
                            cluster.Id
                        ),
                        session,
                        ct
                    )

                return Option.toObj command.ConfirmedConnections = expected
        }

    /// A prepared cluster never ran, and applying its placement would only report a failure.
    let stop (current: PostgresCluster) (deleted: PostgresCluster) placement session ct =
        if current.IsPrepared then
            placementOf deleted ct
        else
            provisioning.StopAsync(deleted, PostgresApplyTarget.keep placement, session, ct)

    let delete (command: DeletePostgres) (current: PostgresCluster) placement session ct =
        task {
            let! connectionsConfirmed = confirmed command current session ct

            if not connectionsConfirmed then
                return Error(PostgresCommandError.ConnectionsNotConfirmed current.Id)
            else
                let deleted = current.BeginDeletion(clock.GetUtcNow().UtcDateTime, settings.Value.Retention)

                let! started =
                    beginDeletion.Invoke(
                        { Current = current
                          Replacement = deleted
                          ReviewedConnections = command.Accepted |> Option.map _.Connections |> Option.toObj },
                        session,
                        ct
                    )

                match started with
                | PostgresError { Reason = PostgresMutationConflictReason.ManagedDatabaseDependency } when
                    command.Accepted.IsNone
                    ->
                    let! owners = describeOwners.InvokeAsync(current.TenantId, current.Id, session, ct)
                    return Error(PostgresCommandError.KeptByManagedDatabases(current.Id, owners))
                | PostgresError conflict ->
                    return Error(PostgresCommandError.Conflict(conflict.ClusterId, conflict.Reason))
                | PostgresSuccess() ->
                    let! stopped = stop current deleted placement session ct

                    return
                        stopped
                        |> Result.map (fun placement ->
                            { Cluster = deleted
                              Placement = placement
                              AuditEntry = Some(PostgresAudit.entry deleted PostgresAudit.DeletionRequested [])
                              Changed = true
                              LostConnections = None })
        }

    let attempt (command: DeletePostgres) ct =
        task {
            // A user's IDs come only from the authorization, whatever the command carries.
            let command, expectedId =
                match authorizedNames.IdOf(command, actors.Current), command.Accepted with
                | null, Some accepted -> command, accepted.ClusterId
                | null, None -> invalidOp "An automation actor deletes only a cluster that it accepted."
                | authorizedId, _ -> { command with Accepted = None }, authorizedId

            let! loaded = loadCluster.Invoke(command.TenantId, command.Name, ct)

            match loaded with
            | None -> return PostgresCommandRefused(PostgresCommandError.NameNotFound command.Name)
            | Some cluster when cluster.Id <> expectedId ->
                return PostgresCommandRefused(PostgresCommandError.NameNotFound command.Name)
            | Some cluster when PostgresCommandChanges.isStale command.ExpectedVersions cluster ->
                return PostgresCommandRefused(PostgresCommandError.RevisionChanged cluster.Id)
            | Some cluster when cluster.IsDeleted ->
                return! repeated cluster ct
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
                    let usage =
                        PostgresQuotaInput.create
                            placement.Compute.Requests.CpuMillis
                            placement.Compute.Requests.MemoryMi
                            (int64 cluster.Spec.Storage)
                            (int64 cluster.Spec.Instances)

                    return!
                        transaction.RunAsync(
                            { Cluster = cluster
                              Mutation = UpdateQuotaMutation<PostgresQuotaInput>(usage, PostgresQuotaInput.stopped usage) },
                            (fun session token ->
                                task {
                                    let! reloaded = reloadCluster.Invoke(cluster, session, token)

                                    match reloaded with
                                    | None ->
                                        return
                                            Error(
                                                PostgresCommandChanges.refusal command.ExpectedVersions cluster.Id
                                            )
                                    | Some current ->
                                        return!
                                            delete command current placement session token
                                }),
                            ct
                        )
        }

    interface IMediatorOutcomeHandler<DeletePostgres, PostgresCommandOutcome> with
        member _.HandleAsync(command, ct) = PostgresPlacementRetry.run (attempt command) ct
