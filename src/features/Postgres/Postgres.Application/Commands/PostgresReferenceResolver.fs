// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Commands

open System
open System.Threading
open MongoDB.Bson
open Pole.Features.ComputeProfiles.Contracts
open Pole.Features.DeploymentTargets.Contracts
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Creation
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.ResourceGroups.Contracts
open Pole.Features.StorageProfiles.Contracts
open Pole.Workloads

type NamedPostgresReferences =
    { TenantId: string
      ResourceGroupId: string
      IsolationScope: string option
      ComputeProfile: string option
      StorageProfile: string
      StorageSizeGb: int }

type PostgresReferenceIds =
    { TenantId: string
      /// Null for the default scope of the group.
      IsolationScopeId: string
      /// Null when the platform chooses it.
      DeploymentTargetId: string
      Compute: ComputeProfileChoice
      Storage: StorageProfileChoice
      StorageSizeGb: int }

/// What a new cluster will use. Its placement repeats the checks and locks these values when it is created.
type SelectedPostgresReferences =
    { IsolationScopeId: string
      Target: DeploymentTargetLookupDto
      Compute: ResolvedComputeProfile
      Storage: ResolvedStorageProfile }

    member this.NewPlacement() : PostgresNewPlacement =
        { DeploymentId = ObjectId.GenerateNewId().ToString()
          IsolationScopeId = this.IsolationScopeId
          Target =
            ResolvedResourceDeploymentTarget(this.Target.Id, this.Target.WorkloadConfiguration.Revision, null)
          Compute = PostgresResourceDeploymentMappings.compute this.Compute
          Storage = PostgresResourceDeploymentMappings.storage this.Storage }

    member this.Usage(cluster: PostgresCluster) =
        PostgresQuotaInput.create
            this.Compute.Requests.CpuMillis
            this.Compute.Requests.MemoryMi
            (int64 cluster.Spec.Storage)
            (int64 cluster.Spec.Instances)

/// Turns the names or accepted IDs of a command into what a new cluster will use. The owners of the references answer
/// for a name; this class sets the order and turns their answers into those of a PostgreSQL command.
type PostgresReferenceResolver
    (
        resolveScope: ResolveNamedIsolationScope,
        admitTarget: AdmitDeploymentTargetForNewWorkload,
        chooseCompute: ChooseComputeProfile,
        chooseStorage: ChooseStorageProfile
    ) =
    let unavailable reference name =
        Error(PostgresCommandError.ReferenceUnavailable(reference, name))

    let selectTarget (ids: PostgresReferenceIds) ct =
        task {
            let! admitted =
                admitTarget.Invoke(
                    DeploymentTargetAdmissionRequest(
                        ids.TenantId,
                        PostgresResourceDeployment.ResourceType,
                        ids.IsolationScopeId,
                        ids.DeploymentTargetId,
                        DeploymentTargetRequiredCapabilities.None
                    ),
                    ct
                )

            return
                TypedResultInterop.targetAdmission admitted
                |> Result.mapError (CreateTarget >> PostgresCommandError.Creation)
        }

    let selectCompute (ids: PostgresReferenceIds) targetId ct =
        task {
            let! chosen =
                chooseCompute.Invoke(
                    ChooseComputeProfileRequest(
                        ids.Compute,
                        targetId,
                        ids.TenantId,
                        PostgresResourceDeployment.ResourceType
                    ),
                    ct
                )

            return
                match chosen.Value with
                | :? NamedComputeProfileUnavailable as missing ->
                    unavailable PostgresReference.ComputeProfile missing.TechnicalName
                | :? ComputeProfileResolutionError as error -> Error(PostgresCommandError.Compute error)
                | :? ResolvedComputeProfile as profile when not (String.IsNullOrWhiteSpace profile.RuntimeClassName) ->
                    Error PostgresCommandError.ComputeRuntimeClassUnsupported
                | :? ResolvedComputeProfile as profile -> Ok profile
                | _ -> invalidOp "Unsupported PostgreSQL compute profile choice."
        }

    let selectStorage (ids: PostgresReferenceIds) targetId ct =
        task {
            let! chosen =
                chooseStorage.Invoke(
                    ChooseStorageProfileRequest(
                        ids.Storage,
                        targetId,
                        ids.TenantId,
                        PostgresResourceDeployment.ResourceType,
                        ids.StorageSizeGb
                    ),
                    ct
                )

            return
                match chosen.Value with
                | :? NamedStorageProfileUnavailable as missing ->
                    unavailable PostgresReference.StorageProfile missing.TechnicalName
                | :? StorageProfileResolutionError as error -> Error(PostgresCommandError.Storage error)
                | :? ResolvedStorageProfile as profile -> Ok profile
                | _ -> invalidOp "Unsupported PostgreSQL storage profile choice."
        }

    /// Finishes each reference before it looks at the next one, so that a refusal says nothing about a later one.
    member _.SelectAsync(ids: PostgresReferenceIds, ct: CancellationToken) =
        task {
            match! selectTarget ids ct with
            | Error error -> return Error error
            | Ok target ->
                match! selectCompute ids target.Id ct with
                | Error error -> return Error error
                | Ok compute ->
                    let! storage = selectStorage ids target.Id ct

                    return
                        storage
                        |> Result.map (fun storage ->
                            { IsolationScopeId = ids.IsolationScopeId
                              Target = target
                              Compute = compute
                              Storage = storage })
        }

    member this.ResolveAsync(names: NamedPostgresReferences, ct: CancellationToken) =
        task {
            let! scope =
                task {
                    match names.IsolationScope with
                    | None -> return Ok null
                    | Some name when not (ResourceTechnicalName.IsValid name) ->
                        return unavailable PostgresReference.IsolationScope name
                    | Some name ->
                        let! resolved =
                            resolveScope.Invoke(
                                NamedIsolationScopeRequest(names.TenantId, names.ResourceGroupId, name),
                                ct
                            )

                        return
                            match resolved.Value with
                            | :? IsolationScopePlanningSnapshot as scope -> Ok scope.IsolationScopeId
                            | _ -> unavailable PostgresReference.IsolationScope name
                }

            match scope with
            | Error error -> return Error error
            | Ok scopeId ->
                return!
                    this.SelectAsync(
                        { TenantId = names.TenantId
                          IsolationScopeId = scopeId
                          DeploymentTargetId = null
                          Compute =
                            match names.ComputeProfile with
                            | Some name -> ComputeProfileChoice(NamedComputeProfile name)
                            | None -> ComputeProfileChoice(DefaultComputeProfile())
                          Storage = StorageProfileChoice(NamedStorageProfile names.StorageProfile)
                          StorageSizeGb = names.StorageSizeGb },
                        ct
                    )
        }
