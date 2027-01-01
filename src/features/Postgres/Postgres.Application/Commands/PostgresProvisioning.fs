// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Commands

open System
open System.Threading
open MongoDB.Driver
open Pole.Features.GitOps.Contracts
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Creation
open Pole.Features.Postgres.Application.Credentials
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.ResourceGroups.Contracts
open Pole.Features.Secrets.Contracts

type PostgresPreparation =
    { Cluster: PostgresCluster
      Placement: PostgresNewPlacement
      StorageProfileName: string }

type PostgresActivation =
    { Current: PostgresCluster
      Capacity: PostgresDesiredCapacity
      Placement: ResourceDeploymentPlanningItem
      /// The compute profile that the quota of this command was reserved with.
      ExpectedComputeProfileId: string
      Compute: ResourceDeploymentComputeConfiguration }

type PostgresApplyTarget =
    { Placement: ResourceDeploymentPlanningItem
      ComputeProfileId: string
      /// None keeps the compute configuration of the placement.
      ReplacementCompute: ResourceDeploymentComputeConfiguration option }

[<RequireQualifiedAccess>]
module PostgresApplyTarget =
    let keep (placement: ResourceDeploymentPlanningItem) =
        { Placement = placement
          ComputeProfileId = placement.Compute.ComputeProfileId
          ReplacementCompute = None }

/// The writes of the commands. Each runs in the transaction of its command.
type PostgresProvisioning
    (
        placer: PostgresClusterPlacer,
        bootstrap: PostgresBootstrapInitializer,
        applyPlacements: RequestResourceDeploymentSetApply,
        persistUpdated: PersistUpdatedPostgresCluster,
        recordRetention: RecordResourceRetention,
        git: IGitOwnership
    ) =

    let configured (activation: PostgresActivation) session ct =
        task {
            let current = activation.Current
            let capacity = activation.Capacity

            if not current.IsPrepared then
                return Ok(current.UpdateDesiredState(capacity.Instances, capacity.Storage, capacity.ReplicationMode))
            else
                let! initialized =
                    bootstrap.InvokeAsync(
                        { Cluster = current
                          Placement =
                            BootstrapSecretPlacement(
                                current.ResourceGroupId,
                                activation.Placement.IsolationScopeId,
                                activation.Placement.DeploymentId
                            )
                          Capacity = capacity },
                        session,
                        ct
                    )

                return
                    match initialized with
                    | PostgresBootstrapInitialized cluster -> Ok cluster
                    | PostgresBootstrapUnavailable reason ->
                        Error(PostgresCommandError.BootstrapSecretUnavailable reason)
                    | PostgresBootstrapChanged -> Error PostgresCommandError.BootstrapSecretChanged
                    | PostgresBootstrapProtectionUnavailable ->
                        Error PostgresCommandError.BootstrapProtectionUnavailable
                    | PostgresBootstrapValuesTooLarge -> Error PostgresCommandError.BootstrapValuesTooLarge
        }

    let place (preparation: PostgresPreparation) session ct =
        task {
            let cluster = preparation.Cluster

            let! placed =
                placer.PlaceAsync(
                    cluster,
                    PostgresNewPlacements.createRequest cluster preparation.Placement,
                    session,
                    ct
                )

            return
                placed
                |> Result.map (fun placement ->
                    { Cluster = cluster
                      Placement = placement
                      AuditEntry =
                        Some(
                            PostgresAudit.entry
                                cluster
                                PostgresAudit.Created
                                (PostgresAudit.creationChanges
                                    cluster
                                    preparation.StorageProfileName
                                    preparation.Placement.Compute.DisplayName)
                        )
                      Changed = true
                      LostConnections = None })
                |> Result.mapError PostgresCommandError.Creation
        }

    /// The placement is reconciled to this revision. The runtime follows the lifecycle: an active cluster runs, a deleted
    /// one stops.
    let applyPlacement (cluster: PostgresCluster) (target: PostgresApplyTarget) (session: IClientSessionHandle) ct =
        task {
            let! applied =
                applyPlacements.Invoke(
                    ResourceDeploymentSetApplyRequest(
                        cluster.TenantId,
                        PostgresResourceDeployment.ResourceType,
                        cluster.Id,
                        cluster.Revision,
                        [| ResourceDeploymentSetApplyItem(
                               target.Placement.DeploymentId,
                               target.Placement.Revision,
                               ComputeProfileReference(target.ComputeProfileId),
                               PreserveIngress(),
                               Option.toObj target.ReplacementCompute,
                               FixedReplicas = Nullable cluster.Spec.Instances
                           ) |]
                    ),
                    session,
                    ct
                )

            return
                match applied.Value with
                | :? ResourceDeploymentMutationError as error -> Error(PostgresCommandError.Placement error)
                | :? MutatedResourceDeployments as mutated -> Ok(Seq.exactlyOne mutated.Placements)
                | _ -> invalidOp "Unsupported PostgreSQL placement apply outcome."
        }

    let store current next target session ct =
        task {
            match! applyPlacement next target session ct with
            | Error error -> return Error error
            | Ok placement ->
                let! persisted = persistUpdated.Invoke({ Current = current; Replacement = next }, session, ct)

                return
                    match persisted with
                    | PostgresError conflict ->
                        Error(PostgresCommandError.Conflict(conflict.ClusterId, conflict.Reason))
                    | PostgresSuccess() ->
                        Ok
                            { Cluster = next
                              Placement = placement
                              AuditEntry = None
                              Changed = true
                              LostConnections = None }
        }

    /// The cluster exists and may be referred to, but nothing runs until ActivateAsync.
    member _.PrepareAsync(preparation: PostgresPreparation, session: IClientSessionHandle, ct: CancellationToken) =
        place preparation session ct

    /// The cluster is reconciled at once, with a password that is already encrypted.
    member _.CreateAsync
        (
            preparation: PostgresPreparation,
            credential: PreparedManagedSecret,
            session: IClientSessionHandle,
            ct: CancellationToken
        ) =
        task {
            match! place preparation session ct with
            | Error error -> return Error error
            | Ok placed ->
                let! bound = placer.BindCredentialAsync(placed.Cluster, credential, placed.Placement, session, ct)

                return
                    bound
                    |> Result.map (fun () -> placed)
                    |> Result.mapError PostgresCommandError.Creation
        }

    /// The cluster gets its capacity and compute profile, a prepared one also its password, and is reconciled.
    member _.ActivateAsync(activation: PostgresActivation, session: IClientSessionHandle, ct: CancellationToken) =
        task {
            let current = activation.Current
            let! next = configured activation session ct

            match next with
            | Error error -> return Error error
            | Ok next ->
                return!
                    store
                        current
                        next
                        { Placement = activation.Placement
                          ComputeProfileId = activation.ExpectedComputeProfileId
                          ReplacementCompute = Some activation.Compute }
                        session
                        ct
        }

    /// The placement of a deleted cluster stops it. Every request has a higher generation than the ones before it.
    member _.StopAsync(deleted: PostgresCluster, target: PostgresApplyTarget, session: IClientSessionHandle, ct: CancellationToken) =
        applyPlacement deleted target session ct

    /// A deleted cluster is active again, and its placement starts it with the kept volumes and password.
    member _.RestoreAsync
        (
            current: PostgresCluster,
            target: PostgresApplyTarget,
            nowUtc: DateTime,
            session: IClientSessionHandle,
            ct: CancellationToken
        ) =
        task {
            match! store current (current.Restore nowUtc) target session ct with
            | Error error -> return Error error
            | Ok restored ->
                do!
                    recordRetention.Invoke(
                        RecordResourceRetentionRequest(
                            current.TenantId,
                            PostgresResourceDeployment.ResourceType,
                            current.Id,
                            Nullable()
                        ),
                        session,
                        ct
                    )

                return Ok restored
        }

    /// The cluster already is what the command asks for. Only the owner may say so of a cluster of Git.
    member _.KeepAsync
        (current: PostgresCluster, placement: PlacementSummaryDto, session: IClientSessionHandle, ct: CancellationToken)
        =
        task {
            let! allowed =
                git.AllowsApplyAsync(
                    GitOwnedResourceRequest(current.TenantId, PostgresClusterKind.Name, current.Id),
                    session,
                    ct
                )

            return
                if allowed then
                    Ok
                        { Cluster = current
                          Placement = placement
                          AuditEntry = None
                          Changed = false
                          LostConnections = None }
                else
                    Error(
                        PostgresCommandError.Conflict(current.Id, PostgresMutationConflictReason.GitOwnedConfiguration)
                    )
        }
