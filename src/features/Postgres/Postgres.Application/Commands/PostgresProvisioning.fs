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

/// The writes of the commands. Each runs in the transaction of its command.
type PostgresProvisioning
    (
        placer: PostgresClusterPlacer,
        bootstrap: PostgresBootstrapInitializer,
        applyPlacements: RequestResourceDeploymentSetApply,
        persistUpdated: PersistUpdatedPostgresCluster,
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
                      Changed = true })
                |> Result.mapError PostgresCommandError.Creation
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
                let! applied =
                    applyPlacements.Invoke(
                        ResourceDeploymentSetApplyRequest(
                            current.TenantId,
                            PostgresResourceDeployment.ResourceType,
                            current.Id,
                            next.Revision,
                            [| ResourceDeploymentSetApplyItem(
                                   activation.Placement.DeploymentId,
                                   activation.Placement.Revision,
                                   ComputeProfileReference(activation.ExpectedComputeProfileId),
                                   PreserveIngress(),
                                   activation.Compute,
                                   FixedReplicas = Nullable next.Spec.Instances
                               ) |]
                        ),
                        session,
                        ct
                    )

                match applied.Value with
                | :? ResourceDeploymentMutationError as error -> return Error(PostgresCommandError.Placement error)
                | :? MutatedResourceDeployments as mutated ->
                    let! persisted =
                        persistUpdated.Invoke({ Current = current; Replacement = next }, session, ct)

                    return
                        match persisted with
                        | PostgresError conflict ->
                            Error(PostgresCommandError.Conflict(conflict.ClusterId, conflict.Reason))
                        | PostgresSuccess() ->
                            Ok
                                { Cluster = next
                                  Placement = Seq.exactlyOne mutated.Placements
                                  AuditEntry = None
                                  Changed = true }
                | _ -> return invalidOp "Unsupported PostgreSQL placement apply outcome."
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
                          Changed = false }
                else
                    Error(
                        PostgresCommandError.Conflict(current.Id, PostgresMutationConflictReason.GitOwnedConfiguration)
                    )
        }
