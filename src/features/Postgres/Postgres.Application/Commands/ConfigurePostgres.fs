// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Commands

open System
open System.Collections.Immutable
open FluentValidation
open Pole.Actors
open Pole.Features.ComputeProfiles.Contracts
open Pole.Features.Core.Multitenancy
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Domain
open Pole.Features.Quotas.Contracts
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.StorageProfiles.Contracts
open Pole.Mediator

type AcceptedPostgresConfiguration =
    { ClusterId: string
      ComputeProfileId: string }

/// Changes a cluster, and starts one that PreparePostgres made. A value that is left out stays as it is.
[<RequiresTenantPermission(PostgresPermissions.Write)>]
type ConfigurePostgres =
    { TenantId: string
      Name: string
      Instances: int option
      StorageSizeGb: int option
      ReplicationMode: PostgresReplicationMode option
      ComputeProfile: string option
      ExpectedVersions: ImmutableHashSet<ResourceVersion> option
      Accepted: AcceptedPostgresConfiguration option }

    interface IMediatorRequest<PostgresCommandOutcome>

    interface ITenantOperation with
        member this.TenantId = this.TenantId

    interface ITenantResourceCommand with
        member _.ResourceKind = PostgresClusterKind.Name
        member this.ResourceName = this.Name
        member _.Effect = ResourceCommandEffect.Apply

    interface ITenantResourceByNameOperation<PostgresCluster> with
        member this.ResourceName = this.Name

type ConfigurePostgresValidator() as this =
    inherit AbstractValidator<ConfigurePostgres>()

    do
        this
            .RuleFor(_.Instances)
            .Must(fun instances -> Option.forall (fun value -> value > 0) instances)
            .WithMessage("Instances must be greater than zero.")
        |> ignore

        this
            .RuleFor(_.StorageSizeGb)
            .Must(fun storage -> Option.forall (fun value -> value > 0) storage)
            .WithMessage("Storage must be greater than zero.")
        |> ignore

        this
            .RuleFor(_.ReplicationMode)
            .Must(fun mode -> Option.forall Enum.IsDefined mode)
            .WithMessage("Replication mode is not supported.")
        |> ignore

type ConfigurePostgresHandler
    (
        authorizedNames: AuthorizedNames,
        actors: IActorContext,
        loadCluster: LoadPostgresClusterByName,
        reloadCluster: ReloadPostgresCluster,
        loadPlacement: LoadResourceDeployment,
        loadSinglePlacement: LoadSinglePlacement,
        loadPlanning: LoadResourceDeploymentPlanningSnapshot,
        changeCompute: ChangeComputeProfile,
        checkStorageSize: CheckStorageProfileSize,
        provisioning: PostgresProvisioning,
        transaction: PostgresCommandTransaction
    ) =

    /// A placement keeps the values of the profile it already uses, even when that profile is closed now.
    let selectCompute (command: ConfigurePostgres) (current: ResourceDeploymentPlanningItem) ct =
        task {
            let choice =
                match command.Accepted, command.ComputeProfile with
                | Some accepted, _ -> Some(ComputeProfileChoice(AcceptedComputeProfile accepted.ComputeProfileId))
                | None, Some name -> Some(ComputeProfileChoice(NamedComputeProfile name))
                | None, None -> None

            match choice with
            | None -> return Ok current.Compute
            | Some choice ->
                let! selected =
                    changeCompute.Invoke(
                        current.Compute.ComputeProfileId,
                        ChooseComputeProfileRequest(
                            choice,
                            current.DeploymentTargetId,
                            command.TenantId,
                            PostgresResourceDeployment.ResourceType
                        ),
                        ct
                    )

                match selected.Value with
                | :? ComputeProfileKept -> return Ok current.Compute
                | :? ResolvedComputeProfile as profile when not (String.IsNullOrWhiteSpace profile.RuntimeClassName) ->
                    return Error PostgresCommandError.ComputeRuntimeClassUnsupported
                | :? ResolvedComputeProfile as profile -> return Ok(PostgresResourceDeploymentMappings.compute profile)
                | :? NamedComputeProfileUnavailable as unavailable ->
                    return
                        Error(
                            PostgresCommandError.ReferenceUnavailable(
                                PostgresReference.ComputeProfile,
                                unavailable.TechnicalName
                            )
                        )
                | :? ComputeProfileResolutionError as error -> return Error(PostgresCommandError.Compute error)
                | _ -> return invalidOp "Unsupported PostgreSQL compute profile change."
        }

    /// The check of a storage profile that cannot expand volumes (#487) belongs here, and next to the same call of the
    /// GitOps plan (PostgresPlanning).
    let checkStorage (cluster: PostgresCluster) sizeGb ct =
        task {
            if sizeGb = cluster.Spec.Storage then
                return Ok()
            else
                let! result = checkStorageSize.Invoke(cluster.Spec.StorageProfileId, sizeGb, ct)

                return TypedResultInterop.storageProfileSize result |> Result.mapError PostgresCommandError.Storage
        }

    /// Reads the placement in the transaction, so the platform's own progress on it never refuses a user.
    let readPlacement (cluster: PostgresCluster) session ct =
        task {
            let! loaded =
                loadPlanning.Invoke(
                    ResourceDeploymentPlanningRequest(
                        cluster.TenantId,
                        PostgresResourceDeployment.ResourceType,
                        cluster.Id
                    ),
                    session,
                    ct
                )

            return
                match loaded.Value with
                | :? ResourceDeploymentPlanningSnapshot as snapshot when snapshot.Items.Count = 1 ->
                    let placement = snapshot.Items[0]

                    if placement.State = ResourceDeploymentPlanningState.Deleting then
                        Error(ResourceDeploymentMutationError(ResourceDeploymentPendingDeletion cluster.Id))
                    else
                        Ok placement
                | :? ResourceDeploymentPlanningSnapshot ->
                    Error(ResourceDeploymentMutationError(ResourceDeploymentCardinalityConflict cluster.Id))
                | :? ResourceDeploymentPlanningUnavailable ->
                    Error(ResourceDeploymentMutationError(ResourceDeploymentMutationNotFound cluster.Id))
                | _ -> invalidOp "Unsupported PostgreSQL placement planning outcome."
                |> Result.mapError PostgresCommandError.Placement
        }

    let write
        (command: ConfigurePostgres)
        (cluster: PostgresCluster)
        (capacity: PostgresDesiredCapacity)
        (planned: ResourceDeploymentPlanningItem)
        (compute: ResourceDeploymentComputeConfiguration)
        ct
        =
        task {
            // A user who saves the same values changes nothing. A Git run sends the command only when its plan found a
            // difference, which can also be in the placement, so it always writes.
            let unchanged =
                command.Accepted.IsNone
                && not cluster.IsPrepared
                && cluster.Spec.Instances = capacity.Instances
                && cluster.Spec.Storage = capacity.Storage
                && cluster.Spec.ReplicationMode = capacity.ReplicationMode
                && compute.ComputeProfileId = planned.Compute.ComputeProfileId

            let! kept =
                if unchanged then
                    loadPlacement.Invoke(
                        LoadResourceDeploymentRequest(
                            cluster.TenantId,
                            PostgresResourceDeployment.ResourceType,
                            cluster.Id
                        ),
                        ct
                    )
                else
                    Threading.Tasks.Task.FromResult<PlacementSummaryDto>(null)

            let usage (values: ResourceDeploymentComputeConfiguration) storage instances =
                PostgresQuotaInput.create
                    values.Requests.CpuMillis
                    values.Requests.MemoryMi
                    (int64 storage)
                    (int64 instances)

            return!
                transaction.RunAsync(
                    { Cluster = cluster
                      Mutation =
                        UpdateQuotaMutation<PostgresQuotaInput>(
                            usage planned.Compute cluster.Spec.Storage cluster.Spec.Instances,
                            usage compute capacity.Storage capacity.Instances
                        ) },
                    (fun session token ->
                        task {
                            let! reloaded = reloadCluster.Invoke(cluster, session, token)

                            match reloaded with
                            | None -> return Error(PostgresCommandChanges.refusal command.ExpectedVersions cluster.Id)
                            | Some current when not (isNull kept) ->
                                return! provisioning.KeepAsync(current, kept, session, token)
                            | Some current ->
                                let! placement = readPlacement current session token

                                match placement with
                                | Error error -> return Error error
                                | Ok placement ->
                                    let! activated =
                                        provisioning.ActivateAsync(
                                            { Current = current
                                              Capacity = capacity
                                              Placement = placement
                                              ExpectedComputeProfileId = planned.Compute.ComputeProfileId
                                              Compute = compute },
                                            session,
                                            token
                                        )

                                    match activated with
                                    | Error error -> return Error error
                                    | Ok placed ->
                                        let changes =
                                            PostgresAudit.updateChanges
                                                current
                                                placed.Cluster
                                                (planned.Compute.ComputeProfileId, planned.Compute.DisplayName)
                                                (compute.ComputeProfileId, compute.DisplayName)

                                        // Git configures every cluster that it prepared, so that step alone is not worth
                                        // a record. A user who starts a prepared cluster did something.
                                        return
                                            Ok
                                                { placed with
                                                    AuditEntry =
                                                        if changes.IsEmpty && command.Accepted.IsSome then
                                                            None
                                                        else
                                                            Some(
                                                                PostgresAudit.entry
                                                                    placed.Cluster
                                                                    PostgresAudit.Updated
                                                                    changes
                                                            ) }
                        }),
                    ct
                )
        }

    interface IMediatorOutcomeHandler<ConfigurePostgres, PostgresCommandOutcome> with
        member _.HandleAsync(command, ct) =
            task {
                // A user's IDs come only from the authorization, whatever the command carries.
                let command, expectedId =
                    match authorizedNames.IdOf(command, actors.Current), command.Accepted with
                    | null, Some accepted -> command, accepted.ClusterId
                    | null, None ->
                        invalidOp "An automation actor configures only a cluster that it accepted."
                    | authorizedId, _ -> { command with Accepted = None }, authorizedId

                let! loaded = loadCluster.Invoke(command.TenantId, command.Name, ct)

                match loaded with
                | None -> return PostgresCommandRefused(PostgresCommandError.NameNotFound command.Name)
                | Some cluster when cluster.Id <> expectedId ->
                    return PostgresCommandRefused(PostgresCommandError.NameNotFound command.Name)
                | Some cluster when PostgresCommandChanges.isStale command.ExpectedVersions cluster ->
                    return PostgresCommandRefused(PostgresCommandError.RevisionChanged cluster.Id)
                | Some cluster when (cluster.Lifecycle :? DeletingPostgresClusterLifecycle) ->
                    return PostgresCommandRefused(PostgresCommandError.ClusterDeleting cluster.Id)
                | Some cluster ->
                    let capacity =
                        { Instances = defaultArg command.Instances cluster.Spec.Instances
                          Storage = defaultArg command.StorageSizeGb cluster.Spec.Storage
                          ReplicationMode = defaultArg command.ReplicationMode cluster.Spec.ReplicationMode }

                    if not (PostgresReplication.valid capacity.Instances capacity.ReplicationMode) then
                        return PostgresCommandRefused(PostgresCommandError.SynchronousHaRequired cluster.Id)
                    // CloudNativePG refuses to shrink a volume, so the disk would keep its size while its quota is
                    // released. A prepared cluster has no volume yet.
                    elif not cluster.IsPrepared && capacity.Storage < cluster.Spec.Storage then
                        return PostgresCommandRefused(PostgresCommandError.StorageShrinkUnsupported cluster.Id)
                    else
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
                                        ResourceDeploymentMutationError(
                                            ResourceDeploymentPlacementUnavailable cluster.Id
                                        )
                                    )
                                )
                        else
                            let! compute = selectCompute command placement ct

                            match compute with
                            | Error error -> return PostgresCommandRefused error
                            | Ok compute ->
                                let! storage = checkStorage cluster capacity.Storage ct

                                match storage with
                                | Error error -> return PostgresCommandRefused error
                                | Ok() -> return! write command cluster capacity placement compute ct
            }
