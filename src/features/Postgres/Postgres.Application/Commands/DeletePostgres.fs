// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Commands

open System
open System.Collections.Generic
open System.Collections.Immutable
open FluentValidation
open Pole.Actors
open Pole.Features.Core.Multitenancy
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Lifecycle
open Pole.Features.Postgres.Domain
open Pole.Features.Quotas.Contracts
open Pole.Features.ResourceConnections.Contracts
open Pole.Features.ResourceDeployments.Contracts
open Pole.Mediator

type AcceptedPostgresRemoval =
    { ClusterId: string
      Connections: IReadOnlyList<ResourceConnectionPlanningVersion> }

/// Accepts the deletion of a cluster and its data. FinalizePostgresClusterDeletion erases them later, when nothing runs
/// any more.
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
        deletePlacement: RequestResourceDeploymentDeletion,
        transaction: PostgresCommandTransaction,
        clock: TimeProvider
    ) =

    let repeated (cluster: PostgresCluster) ct =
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

            if isNull placement then
                return PostgresCommandRefused(PostgresCommandError.DeletionPlacementMissing cluster.Id)
            else
                return!
                    transaction.RunUnchangedAsync(
                        { Cluster = cluster
                          Placement = placement
                          AuditEntry = None
                          Changed = false },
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

    let delete (command: DeletePostgres) (current: PostgresCluster) computeProfileId session ct =
        task {
            let! connectionsConfirmed = confirmed command current session ct

            if not connectionsConfirmed then
                return Error(PostgresCommandError.ConnectionsNotConfirmed current.Id)
            else
                let deleting = current.BeginDeletion(clock.GetUtcNow().UtcDateTime)

                let! started =
                    beginDeletion.Invoke(
                        { Current = current
                          Replacement = deleting
                          ReviewedConnections = command.Accepted |> Option.map _.Connections |> Option.toObj },
                        session,
                        ct
                    )

                match started with
                | PostgresError conflict ->
                    return Error(PostgresCommandError.Conflict(conflict.ClusterId, conflict.Reason))
                | PostgresSuccess() ->
                    let! deleted =
                        deletePlacement.Invoke(
                            ResourceDeploymentMutationRequest(
                                current.TenantId,
                                PostgresResourceDeployment.ResourceType,
                                current.Id,
                                ComputeProfileReference computeProfileId
                            ),
                            session,
                            ct
                        )

                    return
                        match TypedResultInterop.resourceDeploymentMutation deleted with
                        | Error error -> Error(PostgresCommandError.Placement error)
                        | Ok placement ->
                            Ok
                                { Cluster = deleting
                                  Placement = placement
                                  AuditEntry = Some(PostgresAudit.entry current PostgresAudit.DeletionRequested [])
                                  Changed = true }
        }

    interface IMediatorOutcomeHandler<DeletePostgres, PostgresCommandOutcome> with
        member _.HandleAsync(command, ct) =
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
                | Some cluster when (cluster.Lifecycle :? DeletingPostgresClusterLifecycle) ->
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
                                  Mutation = DeleteQuotaMutation<PostgresQuotaInput>(usage) },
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
                                                delete command current placement.Compute.ComputeProfileId session token
                                    }),
                                ct
                            )
            }
