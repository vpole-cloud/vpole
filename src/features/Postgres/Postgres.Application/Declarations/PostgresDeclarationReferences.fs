// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Declarations

open System.Threading
open System.Threading.Tasks
open Pole.Database
open Pole.Features.ComputeProfiles.Contracts
open Pole.Features.DeploymentTargets.Contracts
open Pole.Features.GitOps.Contracts
open Pole.Features.Postgres.Application.Common
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.StorageProfiles.Contracts

type private PostgresCatalogReferences =
    { TargetId: string
      ComputeId: string
      StorageId: string
      Placement: ResourceDeploymentPlanningItem }

type PostgresDeclarationReferences
    (
        git: IGitOpsMutations,
        transactions: MongoRunTransaction,
        resolveTarget: ResolveNamedDeploymentTarget,
        findComputeId: FindComputeProfileId,
        findStorageId: FindStorageProfileId,
        planning: PostgresPlanningReader,
        selectCompute: SelectPlacementCompute,
        selectStorage: SelectPlacementStorage
    ) =

    let pin (operation: GitOperationInput) address id ct =
        task {
            let! pinned =
                git.PinReferenceAsync(
                    PinGitReferenceRequest(operation.Context, operation.ResourceId, GitReferenceTarget(address, id)),
                    ct
                )

            match pinned.Value with
            | :? GitReferencePinned as accepted -> return Ok accepted.ResourceId
            | :? StaleGitExecution as stale -> return Error(stale :> IDeclarationFailure)
            | _ -> return invalidOp "Unsupported PostgreSQL reference pinning outcome."
        }

    member _.PrepareAsync
        (operation: GitOperationInput, ct: CancellationToken)
        : Task<PrepareDeclarationReferencesOutcome> =
        task {
            let spec = DeclarationJson.Read<PostgresDeclaration> operation.Declaration.Spec

            let targetAddress =
                ResourceAddress("DeploymentTarget", spec.Placement.DeploymentTarget)

            let computeAddress =
                ResourceAddress("ComputeProfile", spec.Placement.ComputeProfile)

            let storageAddress = ResourceAddress("StorageProfile", spec.Storage.Profile)

            let! pinned =
                transactions.InvokeOutcomeAsync<PostgresCatalogReferences>(
                    (fun transaction token ->
                        task {
                            let! target =
                                git.ResolveAcceptedAsync(
                                    ResolveAcceptedGitReferenceRequest(
                                        operation.Context,
                                        operation.ResourceId,
                                        targetAddress
                                    ),
                                    transaction.Session,
                                    token
                                )

                            let! compute =
                                git.ResolveAcceptedAsync(
                                    ResolveAcceptedGitReferenceRequest(
                                        operation.Context,
                                        operation.ResourceId,
                                        computeAddress
                                    ),
                                    transaction.Session,
                                    token
                                )

                            let! storage =
                                git.ResolveAcceptedAsync(
                                    ResolveAcceptedGitReferenceRequest(
                                        operation.Context,
                                        operation.ResourceId,
                                        storageAddress
                                    ),
                                    transaction.Session,
                                    token
                                )

                            let! placement =
                                if isNull target || isNull compute || isNull storage then
                                    planning.LoadCurrentPlacementAsync(
                                        operation.Context.TenantId,
                                        operation.Declaration.Address.Name,
                                        transaction.Session,
                                        token
                                    )
                                else
                                    Task.FromResult<ResourceDeploymentPlanningItem>(null)

                            return
                                transaction.Commit
                                    { TargetId = target
                                      ComputeId = compute
                                      StorageId = storage
                                      Placement = placement }
                        }),
                    ct
                )

            let! target =
                task {
                    if not (isNull pinned.TargetId) then
                        return Ok pinned.TargetId
                    else
                        let! found =
                            resolveTarget.Invoke(
                                NamedDeploymentTargetRequest(
                                    operation.Context.TenantId,
                                    PostgresResourceDeployment.ResourceType,
                                    targetAddress.Name,
                                    not (isNull pinned.Placement) && pinned.Placement.Runs
                                ),
                                ct
                            )

                        match found.Value with
                        | :? DeploymentTargetLookupDto as target -> return! pin operation targetAddress target.Id ct
                        | _ -> return PostgresPlanning.rejected PostgresDeclarationError.DeploymentTargetUnavailable
                }

            let selection targetId profileId =
                PlacementProfileSelection(
                    operation.Context.TenantId,
                    PostgresResourceDeployment.ResourceType,
                    profileId,
                    targetId,
                    pinned.Placement
                )

            // An accepted name keeps its ID for good, so only a profile that the placement may use is accepted.
            let profile pinnedId (address: ResourceAddress) (find: string -> Task<string>) isAvailable unavailable =
                task {
                    if not (isNull pinnedId) then
                        return Ok()
                    else
                        let! id = find address.Name
                        let! available = if isNull id then Task.FromResult false else isAvailable id

                        if available then
                            let! result = pin operation address id ct
                            return result |> Result.map ignore
                        else
                            return PostgresPlanning.rejected unavailable
                }

            let compute targetId =
                task {
                    let! result =
                        profile
                            pinned.ComputeId
                            computeAddress
                            (fun name -> findComputeId.Invoke(name, ct))
                            (fun id ->
                                task {
                                    let! selected = selectCompute.Invoke(selection targetId id, ct)
                                    return not (selected.Value :? PlacementProfileUnavailable)
                                })
                            PostgresDeclarationError.ComputeProfileUnavailable

                    return result |> Result.map (fun () -> targetId)
                }

            let storage targetId =
                profile
                    pinned.StorageId
                    storageAddress
                    (fun name -> findStorageId.Invoke(name, ct))
                    (fun id ->
                        task {
                            let! selected = selectStorage.Invoke(selection targetId id, spec.Storage.SizeGb, ct)
                            return not (selected.Value :? PlacementProfileUnavailable)
                        })
                    PostgresDeclarationError.StorageProfileUnavailable

            let! result =
                Task.FromResult target
                |> PostgresPlanning.bind compute
                |> PostgresPlanning.bind storage

            match result with
            | Ok() -> return PrepareDeclarationReferencesOutcome(DeclarationReferencesPrepared())
            | Error(:? StaleGitExecution as stale) -> return PrepareDeclarationReferencesOutcome(stale)
            | Error failure -> return PrepareDeclarationReferencesOutcome(DeclarationReadBlocked failure)
        }
