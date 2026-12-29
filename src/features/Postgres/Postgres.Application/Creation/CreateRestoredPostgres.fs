// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Creation

open System
open System.Security.Cryptography
open MongoDB.Bson
open Pole.Features.Backups.Contracts
open Pole.Features.ComputeProfiles.Contracts
open Pole.Features.DeploymentTargets.Contracts
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Credentials
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Domain
open Pole.Features.Quotas.Contracts
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.ResourceGroups.Contracts
open Pole.Features.StorageProfiles.Contracts
open Pole.Features.Secrets.Contracts
open Pole.Workloads

type RestoredPostgresConfiguration =
    { Name: string
      ResourceGroupId: string
      Version: int
      Instances: int option
      Storage: int option
      StorageProfileId: string
      ComputeProfileId: string option
      Placement: PlacementRequest option
      ReplicationMode: PostgresReplicationMode option }

type PostgresRestorePlacement = { DeploymentTargetId: string; RuntimeCellId: string }

type PostgresRecovery =
    { Origin: PostgresRecoveryOrigin
      Placement: PostgresRestorePlacement
      RecordTarget: RecordRestoreTargetCreation }

/// A new cluster with the data of a backup. A user creates an empty one with CreatePostgres.
type RestoredPostgresCreation =
    { TenantId: string
      ResourceId: string
      Configuration: RestoredPostgresConfiguration
      Recovery: PostgresRecovery }

type RestoredPostgres =
    { Cluster: PostgresCluster
      Deployment: PlacementSummaryDto }

type RestoredPostgresOutcome =
    | Created of RestoredPostgres
    | Rejected of CreatePostgresClusterError

type private RestoredPostgresPlan =
    { Cluster: PostgresCluster
      Credential: PreparedManagedSecret
      Placement: PostgresNewPlacement
      QuotaInput: PostgresQuotaInput }

type private RestoredPostgresPreparation =
    | Completed of RestoredPostgresOutcome
    | ReadyToCreate of RestoredPostgresPlan

[<RequireQualifiedAccess>]
module private RestoredPostgresWorkflow =
    let private isolationScopeId (request: RestoredPostgresCreation) =
        request.Configuration.Placement
        |> Option.map _.IsolationScopeId
        |> Option.filter (String.IsNullOrWhiteSpace >> not)

    let prepare
        (admitDeploymentTarget: AdmitDeploymentTargetForNewWorkload)
        (resolveComputeProfile: ResolveComputeProfile)
        (resolveStorageProfile: ResolveStorageProfile)
        (createCredential: CreatePostgresCredential)
        (request: RestoredPostgresCreation)
        cancellationToken
        =
        task {
            let! targetResult =
                admitDeploymentTarget.Invoke(
                    DeploymentTargetAdmissionRequest(
                        request.TenantId,
                        PostgresResourceDeployment.ResourceType,
                        isolationScopeId request |> Option.toObj,
                        request.Recovery.Placement.DeploymentTargetId,
                        DeploymentTargetRequiredCapabilities.None
                    ),
                    cancellationToken
                )

            match TypedResultInterop.targetAdmission targetResult with
            | Error error -> return Completed(RestoredPostgresOutcome.Rejected(CreateTarget error))
            | Ok target ->
                let! computeProfileResult =
                    resolveComputeProfile.Invoke(
                        ComputeProfileResolutionRequest(
                            request.Configuration.ComputeProfileId |> Option.toObj,
                            target.Id,
                            request.TenantId,
                            PostgresResourceDeployment.ResourceType
                        ),
                        cancellationToken
                    )

                match TypedResultInterop.computeProfile computeProfileResult with
                | Error error -> return Completed(RestoredPostgresOutcome.Rejected(CreateCompute error))
                | Ok computeProfile when not (String.IsNullOrWhiteSpace computeProfile.RuntimeClassName) ->
                    return
                        Completed(
                            RestoredPostgresOutcome.Rejected(
                                CreateState(
                                    CreatePostgresClusterStateError.PostgresClusterComputeRuntimeClassUnsupported
                                )
                            )
                        )
                | Ok computeProfile ->
                    let requestedStorage =
                        defaultArg request.Configuration.Storage PostgresCluster.DefaultStorage

                    let! storageProfileResult =
                        resolveStorageProfile.Invoke(
                            StorageProfileResolutionRequest(
                                request.Configuration.StorageProfileId,
                                target.Id,
                                request.TenantId,
                                PostgresResourceDeployment.ResourceType,
                                requestedStorage
                            ),
                            cancellationToken
                        )

                    match TypedResultInterop.storageProfile storageProfileResult with
                    | Error error -> return Completed(RestoredPostgresOutcome.Rejected(CreateStorage error))
                    | Ok storageProfile ->
                        let cluster =
                            PostgresCluster.Create(
                                request.TenantId,
                                request.Configuration.Name,
                                request.Configuration.ResourceGroupId,
                                request.Configuration.Version,
                                request.Configuration.StorageProfileId,
                                { Id = Some request.ResourceId
                                  Instances = defaultArg request.Configuration.Instances PostgresCluster.DefaultInstances
                                  Storage = requestedStorage
                                  ReplicationMode = defaultArg request.Configuration.ReplicationMode PostgresReplicationMode.Asynchronous }
                            )

                        let cluster =
                            { cluster with
                                Spec =
                                    { cluster.Spec with
                                        Bootstrap = RecoveryPostgresBootstrap request.Recovery.Origin } }

                        let! credentialResult =
                            createCredential.Invoke(
                                cluster.TenantId,
                                cluster.Id,
                                Convert.ToBase64String(RandomNumberGenerator.GetBytes 32),
                                cancellationToken
                            )

                        match credentialResult with
                        | PostgresError error -> return Completed(RestoredPostgresOutcome.Rejected(CreateCredential error))
                        | PostgresSuccess credential ->
                            let quotaInput =
                                PostgresQuotaInput.create
                                    computeProfile.Requests.CpuMillis
                                    computeProfile.Requests.MemoryMi
                                    (int64 cluster.Spec.Storage)
                                    (int64 cluster.Spec.Instances)

                            return
                                ReadyToCreate(
                                    { Cluster = cluster
                                      Credential = credential
                                      Placement =
                                        { DeploymentId = ObjectId.GenerateNewId().ToString()
                                          IsolationScopeId = isolationScopeId request |> Option.toObj
                                          Target =
                                            ResolvedResourceDeploymentTarget(
                                                target.Id,
                                                target.WorkloadConfiguration.Revision,
                                                null
                                            )
                                          Compute = PostgresResourceDeploymentMappings.compute computeProfile
                                          Storage = PostgresResourceDeploymentMappings.storage storageProfile }
                                      QuotaInput = quotaInput }
                                )
        }

    let execute
        (quotaAdmissionExecutor: IQuotaAdmissionExecutor)
        (placer: PostgresClusterPlacer)
        (recovery: PostgresRecovery)
        (plan: RestoredPostgresPlan)
        cancellationToken
        =
        quotaAdmissionExecutor.ExecuteOutcomeAsync<PostgresQuotaInput, RestoredPostgresOutcome>(
            ExecuteQuotaAdmissionRequest<PostgresQuotaInput, RestoredPostgresOutcome>(
                plan.Cluster.TenantId,
                PostgresQuotaResourceKey.create plan.Cluster.Id,
                CreateQuotaMutation<PostgresQuotaInput>(plan.QuotaInput),
                (fun error -> RestoredPostgresOutcome.Rejected(CreateQuota error)),
                (fun transaction ct ->
                    task {
                        let! placed =
                            placer.PlaceAsync(
                                plan.Cluster,
                                PostgresNewPlacements.createRequest plan.Cluster plan.Placement,
                                transaction.Session,
                                ct
                            )

                        match placed with
                        | Error error -> return transaction.Abort(RestoredPostgresOutcome.Rejected error)
                        | Ok deployment when deployment.RuntimeCellId <> recovery.Placement.RuntimeCellId ->
                            return transaction.Abort(
                                RestoredPostgresOutcome.Rejected(CreateState PostgresClusterRestorePlacementChanged))
                        | Ok deployment ->
                            let! bound =
                                placer.BindCredentialAsync(
                                    plan.Cluster,
                                    plan.Credential,
                                    deployment,
                                    transaction.Session,
                                    ct
                                )

                            match bound with
                            | Error error -> return transaction.Abort(RestoredPostgresOutcome.Rejected error)
                            | Ok() ->
                                let! recorded =
                                    recovery.RecordTarget.Invoke(
                                        RecordRestoreTargetCreationRequest(
                                            plan.Cluster.TenantId,
                                            recovery.Origin.OperationId,
                                            recovery.Origin.ArchiveId,
                                            plan.Cluster.Id
                                        ),
                                        transaction.Session,
                                        ct
                                    )

                                // The restore records itself (#145), so this writes no audit record of a creation.
                                match recorded with
                                | RestoreTargetCreationDecision.Recorded ->
                                    return
                                        transaction.Commit(
                                            RestoredPostgresOutcome.Created
                                                { Cluster = plan.Cluster
                                                  Deployment = deployment }
                                        )
                                | RestoreTargetCreationDecision.AlreadyRecorded ->
                                    return
                                        transaction.Abort(
                                            RestoredPostgresOutcome.Rejected(
                                                CreateState PostgresClusterRestoreTargetAlreadyCreated
                                            )
                                        )
                                | RestoreTargetCreationDecision.OperationUnavailable ->
                                    return
                                        transaction.Abort(
                                            RestoredPostgresOutcome.Rejected(
                                                CreateState PostgresClusterRestoreOperationUnavailable
                                            )
                                        )
                                | _ -> return invalidOp "Unexpected restore target creation decision."
                    })
            ),
            cancellationToken
        )

type RestoredPostgresCreator
    (
        placer: PostgresClusterPlacer,
        resolveStorageProfile: ResolveStorageProfile,
        createCredential: CreatePostgresCredential,
        quotaAdmissionExecutor: IQuotaAdmissionExecutor,
        admitDeploymentTarget: AdmitDeploymentTargetForNewWorkload,
        resolveComputeProfile: ResolveComputeProfile
    ) =

    member _.CreateAsync(request: RestoredPostgresCreation, cancellationToken) =
        task {
            let! preparation =
                RestoredPostgresWorkflow.prepare
                    admitDeploymentTarget
                    resolveComputeProfile
                    resolveStorageProfile
                    createCredential
                    request
                    cancellationToken

            match preparation with
            | Completed outcome -> return outcome
            | ReadyToCreate plan ->
                return!
                    RestoredPostgresWorkflow.execute
                        quotaAdmissionExecutor
                        placer
                        request.Recovery
                        plan
                        cancellationToken
        }
