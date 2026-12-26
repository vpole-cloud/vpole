// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Declarations

open System
open System.Threading
open System.Threading.Tasks
open MongoDB.Driver
open Pole.Features.DeploymentTargets.Contracts
open Pole.Features.GitOps.Contracts
open Pole.Features.GitOps.Primitives
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Mongo
open Pole.Features.Postgres.Application.ManagedDatabases
open Pole.Features.Postgres.Application.Credentials
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.ResourceGroups.Contracts
open Pole.Features.Secrets.Contracts
open Pole.Features.StorageProfiles.Contracts

type PostgresCatalogPlanning =
    { Scope: IsolationScopePlanningSnapshot
      Target: DeploymentTargetPlanningSnapshot
      Compute: ResourceDeploymentComputeConfiguration
      Storage: SelectedPlacementStorage }

type private PostgresCurrentPlanning =
    { Scope: IsolationScopePlanningSnapshot
      Current: PostgresCluster option
      Placements: ResourceDeploymentPlanningSnapshot option
      BootstrapSecretId: string }

type PostgresPlanningDependencies =
    { Current: PostgresCluster option
      Catalog: PostgresCatalogPlanning
      Placements: ResourceDeploymentPlanningSnapshot option
      BootstrapSecretId: string
      Bootstrap: BootstrapSecretReady option
      Credentials: ConsumerSecretPlanningSnapshot option
      Adoption: ManagedSecretAdoptionSnapshot option }

type private PostgresPlanningInput =
    { TenantId: string
      ResourceId: string
      Declaration: CompiledDeclaration
      Phase: DeclarationPhase
      Resolve: string -> string -> Task<string>
      Spec: PostgresDeclaration
      Session: IClientSessionHandle
      CancellationToken: CancellationToken }

[<RequireQualifiedAccess>]
module PostgresPlanning =
    let rejected reason : Result<'a, IDeclarationFailure> =
        Error(PostgresDeclarations.failure reason)

    let bind (next: 'a -> Task<Result<'b, IDeclarationFailure>>) (source: Task<Result<'a, IDeclarationFailure>>) =
        task {
            let! value = source

            match value with
            | Ok accepted -> return! next accepted
            | Error failure -> return Error failure
        }

    let bootstrap (cluster: PostgresCluster) =
        match cluster.Provisioning with
        | :? PreparedPostgresProvisioning as prepared -> Some prepared.Bootstrap
        | :? ConfiguredPostgresProvisioning as configured -> Some configured.Bootstrap
        | _ -> None

    let versions (data: PostgresPlanningDependencies) =
        let catalog = data.Catalog

        [| DeclarationDocumentVersion(
               ResourceGroupVersionKeys.Revision(catalog.Scope.ResourceGroupId),
               catalog.Scope.ResourceGroupRevision
           )
           DeclarationDocumentVersion(
               ResourceGroupVersionKeys.IsolationScopeRevision(catalog.Scope.IsolationScopeId),
               catalog.Scope.ScopeRevision
           )
           DeclarationDocumentVersion(
               DeploymentTargetVersionKeys.Revision(catalog.Target.Target.Id),
               catalog.Target.Target.Revision
           )
           DeclarationDocumentVersion(
               DeploymentTargetVersionKeys.WorkloadConfiguration(catalog.Target.Target.Id),
               catalog.Target.Target.WorkloadConfiguration.Revision
           )
           match data.Placements with
           | Some placements ->
               for placement in placements.Items do
                   DeclarationDocumentVersion(
                       ResourceDeploymentVersionKeys.Revision(placement.DeploymentId),
                       placement.Revision
                   )
           | None -> ()
           match data.Bootstrap with
           | Some ready ->
               DeclarationDocumentVersion(SecretVersionKeys.Revision(ready.Source.SecretId), ready.Source.Revision)

               DeclarationDocumentVersion(
                   SecretVersionKeys.ReferenceFence(ready.Source.SecretId),
                   ready.Source.ReferenceFence
               )

               DeclarationDocumentVersion(SecretVersionKeys.ValueVersion(ready.Source.SecretId), ready.ValueVersion)
           | None -> ()
           match data.Credentials with
           | Some credentials ->
               for secret in credentials.Secrets do
                   DeclarationDocumentVersion(SecretVersionKeys.Revision(secret.SecretId), secret.Revision)
                   DeclarationDocumentVersion(SecretVersionKeys.ReferenceFence(secret.SecretId), secret.ReferenceFence)
           | None -> ()
           match data.Adoption with
           | Some credential ->
               DeclarationDocumentVersion(SecretVersionKeys.Revision(credential.SecretId), credential.Revision)

               DeclarationDocumentVersion(
                   SecretVersionKeys.ReferenceFence(credential.SecretId),
                   credential.ReferenceFence
               )

               DeclarationDocumentVersion(SecretVersionKeys.ValueVersion(credential.SecretId), credential.ValueVersion)
           | None -> () |]

type PostgresPlanningReader
    (
        clusters: IMongoCollection<PostgresCluster>,
        git: IGitOpsMutations,
        loadScope: LoadIsolationScopePlanningSnapshot,
        loadTarget: ResolveDeploymentTargetPlanningSnapshot,
        selectCompute: SelectPlacementCompute,
        selectStorage: SelectPlacementStorage,
        checkStorageSize: CheckStorageProfileSize,
        loadPlacements: LoadResourceDeploymentPlanningSnapshot,
        readBootstrap: ReadBootstrapSecret,
        readAdoption: ReadManagedSecretAdoption,
        loadCredentials: LoadConsumerSecretPlanningSnapshot,
        databaseGuard: PostgresManagedDatabaseGuard
    ) =

    let accepted (input: PostgresPlanningInput) kind name = input.Resolve kind name

    let readScope (input: PostgresPlanningInput) =
        task {
            let! resourceGroupId = accepted input "ResourceGroup" input.Spec.ResourceGroup

            let! scopeId =
                if isNull input.Spec.Placement.IsolationScope then
                    Task.FromResult<string>(null)
                else
                    accepted input "IsolationScope" input.Spec.Placement.IsolationScope

            if isNull resourceGroupId then
                return PostgresPlanning.rejected PostgresDeclarationError.ResourceGroupUnavailable
            elif not (isNull input.Spec.Placement.IsolationScope) && isNull scopeId then
                return PostgresPlanning.rejected PostgresDeclarationError.IsolationScopeUnavailable
            else
                let! loaded =
                    loadScope.Invoke(
                        IsolationScopePlanningRequest(input.TenantId, resourceGroupId, scopeId),
                        input.Session,
                        input.CancellationToken
                    )

                match loaded.Value with
                | :? IsolationScopePlanningSnapshot as scope -> return Ok scope
                | :? IsolationScopePlanningUnavailable ->
                    return PostgresPlanning.rejected PostgresDeclarationError.IsolationScopeUnavailable
                | _ -> return invalidOp "Unsupported isolation scope planning outcome."
        }

    let readCurrent (input: PostgresPlanningInput) (scope: IsolationScopePlanningSnapshot) =
        task {
            let! found =
                clusters
                    .Find(input.Session, PostgresFilters.byId input.TenantId input.ResourceId)
                    .FirstOrDefaultAsync(input.CancellationToken)

            let current = if isNull (box found) then None else Some found
            let! sourceId = accepted input "Secret" input.Spec.BootstrapPassword.Secret

            let! placement =
                match current with
                | None -> Task.FromResult<ResourceDeploymentPlanningSnapshot option>(None)
                | Some resource ->
                    task {
                        let! loaded =
                            loadPlacements.Invoke(
                                ResourceDeploymentPlanningRequest(
                                    resource.TenantId,
                                    PostgresResourceDeployment.ResourceType,
                                    resource.Id
                                ),
                                input.Session,
                                input.CancellationToken
                            )

                        match loaded.Value with
                        | :? ResourceDeploymentPlanningSnapshot as value -> return Some value
                        | :? ResourceDeploymentPlanningUnavailable -> return None
                        | _ -> return invalidOp "Unsupported PostgreSQL placement planning outcome."
                    }

            let! dependencyBlocksUpdate =
                match current with
                | Some resource when PostgresDeclarations.replicationMode input.Spec <> PostgresReplicationMode.SynchronousHa ||
                                     PostgresDeclarations.instances input.Spec < 3 ->
                    databaseGuard.HasLiveDependenciesAsync(resource.TenantId, resource.Id, input.Session, input.CancellationToken)
                | _ -> Task.FromResult false

            match current, placement with
            | Some _, _ when dependencyBlocksUpdate ->
                return PostgresPlanning.rejected PostgresDeclarationError.ManagedDatabaseDependency
            | Some resource, _ when (resource.Lifecycle :? DeletingPostgresClusterLifecycle) ->
                return PostgresPlanning.rejected PostgresDeclarationError.ResourceDeleting
            | Some resource, _ when resource.Name <> input.Declaration.Address.Name ->
                return Error(DeclarationIdentityChanged() :> IDeclarationFailure)
            | Some _, None -> return PostgresPlanning.rejected PostgresDeclarationError.PlacementUnavailable
            | Some resource, Some placed when
                placed.Items.Count <> 1
                || placed.Items[0].ResourceGroupId <> resource.ResourceGroupId
                || placed.Items[0].State = ResourceDeploymentPlanningState.Deleting
                || isNull placed.Items[0].Storage
                ->
                return PostgresPlanning.rejected PostgresDeclarationError.PlacementUnavailable
            | None, _ when input.Phase <> DeclarationPhase.Prepare ->
                return PostgresPlanning.rejected PostgresDeclarationError.PlacementUnavailable
            | _ when isNull sourceId ->
                return PostgresPlanning.rejected PostgresDeclarationError.BootstrapSecretUnavailable
            | _ ->
                return
                    Ok
                        { Scope = scope
                          Current = current
                          Placements = placement
                          BootstrapSecretId = sourceId }
        }

    let readTarget (input: PostgresPlanningInput) (current: PostgresCurrentPlanning) =
        task {
            let! targetId = accepted input ClusterReference.Address.Kind ClusterReference.Address.Name

            if isNull targetId then
                return PostgresPlanning.rejected PostgresDeclarationError.DeploymentTargetUnavailable
            else
                let! loaded =
                    loadTarget.Invoke(
                        DeploymentTargetPlanningRequest(
                            input.TenantId,
                            PostgresResourceDeployment.ResourceType,
                            current.Scope.IsolationScopeId,
                            targetId,
                            DeploymentTargetRequiredCapabilities.None,
                            current.Placements |> Option.exists (fun placements -> placements.Items[0].Runs)
                        ),
                        input.Session,
                        input.CancellationToken
                    )

                match loaded.Value with
                | :? DeploymentTargetPlanningSnapshot as target -> return Ok(current, target)
                | :? DeploymentTargetPlanningUnavailable ->
                    return PostgresPlanning.rejected PostgresDeclarationError.DeploymentTargetUnavailable
                | _ -> return invalidOp "Unsupported deployment target planning outcome."
        }

    let selection
        (input: PostgresPlanningInput)
        (current: PostgresCurrentPlanning)
        (target: DeploymentTargetPlanningSnapshot)
        profileId
        =
        PlacementProfileSelection(
            input.TenantId,
            PostgresResourceDeployment.ResourceType,
            profileId,
            target.Target.Id,
            current.Placements
            |> Option.map (fun placements -> placements.Items[0])
            |> Option.toObj
        )

    let readCompute (input: PostgresPlanningInput) (current: PostgresCurrentPlanning, target) =
        task {
            let! id = accepted input "ComputeProfile" input.Spec.Placement.ComputeProfile

            if isNull id then
                return PostgresPlanning.rejected PostgresDeclarationError.ComputeProfileUnavailable
            else
                let! selected = selectCompute.Invoke(selection input current target id, input.CancellationToken)

                match selected.Value with
                | :? ResourceDeploymentComputeConfiguration as compute -> return Ok(current, target, compute)
                | :? PlacementProfileUnavailable ->
                    return PostgresPlanning.rejected PostgresDeclarationError.ComputeProfileUnavailable
                | _ -> return invalidOp "Unsupported compute profile selection outcome."
        }

    let readStorage (input: PostgresPlanningInput) (current: PostgresCurrentPlanning, target, compute) =
        task {
            let! id = accepted input "StorageProfile" input.Spec.Storage.Profile

            if isNull id then
                return PostgresPlanning.rejected PostgresDeclarationError.StorageProfileUnavailable
            else
                let! selected =
                    selectStorage.Invoke(
                        selection input current target id,
                        input.Spec.Storage.SizeGb,
                        input.CancellationToken
                    )

                match selected.Value with
                | :? SelectedPlacementStorage as storage ->
                    return
                        Ok
                            { Current = current.Current
                              Catalog =
                                { Scope = current.Scope
                                  Target = target
                                  Compute = compute
                                  Storage = storage }
                              Placements = current.Placements
                              BootstrapSecretId = current.BootstrapSecretId
                              Bootstrap = None
                              Credentials = None
                              Adoption = None }
                | :? PlacementProfileUnavailable ->
                    return PostgresPlanning.rejected PostgresDeclarationError.StorageProfileUnavailable
                | _ -> return invalidOp "Unsupported storage profile selection outcome."
        }

    let checkIdentity (input: PostgresPlanningInput) (data: PostgresPlanningDependencies) =
        task {
            match data.Current, data.Placements with
            | Some current, Some placements ->
                let placement = placements.Items[0]

                let bootstrapChanged =
                    match PostgresPlanning.bootstrap current with
                    | None -> false
                    | Some bootstrap ->
                        bootstrap.SourceSecretId <> data.BootstrapSecretId
                        || bootstrap.SourceKey <> input.Spec.BootstrapPassword.Key

                let changed =
                    current.ResourceGroupId <> data.Catalog.Scope.ResourceGroupId
                    || placement.IsolationScopeId <> data.Catalog.Scope.IsolationScopeId
                    || placement.DeploymentTargetId <> data.Catalog.Target.Target.Id
                    || current.Spec.Version <> input.Spec.Version
                    || current.Spec.StorageProfileId <> data.Catalog.Storage.Configuration.StorageProfileId
                    || placement.Storage <> data.Catalog.Storage.Configuration
                    || bootstrapChanged

                if changed then
                    return Error(DeclarationReplacementRequired() :> IDeclarationFailure)
                else
                    return Ok data
            | _ -> return Ok data
        }

    let checkCapacity (input: PostgresPlanningInput) (data: PostgresPlanningDependencies) =
        task {
            if not (String.IsNullOrWhiteSpace data.Catalog.Compute.RuntimeClassName) then
                return PostgresPlanning.rejected PostgresDeclarationError.ComputeRuntimeClassUnsupported
            else
                match data.Current with
                | Some current when not current.IsPrepared && input.Spec.Storage.SizeGb < current.Spec.Storage ->
                    return PostgresPlanning.rejected PostgresDeclarationError.StorageShrinkUnsupported
                | Some current when input.Spec.Storage.SizeGb <> current.Spec.Storage ->
                    let! checkedSize =
                        checkStorageSize.Invoke(
                            current.Spec.StorageProfileId,
                            input.Spec.Storage.SizeGb,
                            input.CancellationToken
                        )

                    match TypedResultInterop.storageProfileSize checkedSize with
                    | Ok() -> return Ok data
                    | Error _ -> return PostgresPlanning.rejected PostgresDeclarationError.StorageProfileUnavailable
                | _ -> return Ok data
        }

    let readManagedCredential
        (input: PostgresPlanningInput)
        (data: PostgresPlanningDependencies)
        (current: PostgresCluster)
        (placements: ResourceDeploymentPlanningSnapshot)
        =
        task {
            let bootstrap = PostgresPlanning.bootstrap current |> Option.get

            let references =
                [| ConsumerSecretKeyReference(bootstrap.CredentialId, PostgresManagedSecret.usernameKey)
                   ConsumerSecretKeyReference(bootstrap.CredentialId, PostgresManagedSecret.passwordKey) |]

            let! loaded =
                loadCredentials.Invoke(
                    ConsumerSecretPlanningRequest(
                        current.TenantId,
                        current.ResourceGroupId,
                        data.Catalog.Scope.IsolationScopeId,
                        PostgresResourceDeployment.ResourceType,
                        current.Id,
                        references,
                        references,
                        [| placements.Items[0].DeploymentId |]
                    ),
                    input.Session,
                    input.CancellationToken
                )

            match loaded.Value with
            | :? ConsumerSecretPlanningSnapshot as credentials ->
                return
                    Ok
                        { data with
                            Credentials = Some credentials }
            | :? ConsumerSecretReferenceUnavailable ->
                return PostgresPlanning.rejected PostgresDeclarationError.BootstrapCredentialUnavailable
            | _ -> return invalidOp "Unsupported PostgreSQL managed credential planning outcome."
        }

    let readCredential (input: PostgresPlanningInput) (data: PostgresPlanningDependencies) =
        task {
            match input.Phase, data.Current, data.Placements with
            | _, Some current, Some _ when (current.Provisioning :? DirectPostgresProvisioning) ->
                let! loaded =
                    readAdoption.Invoke(
                        ReadManagedSecretAdoptionRequest(
                            current.TenantId,
                            PostgresManagedSecret.owner current.Id,
                            current.ResourceGroupId,
                            data.Catalog.Scope.IsolationScopeId,
                            ManagedSecretIdentityExpectation(PostgresManagedSecret.usernameKey, PostgresManagedSecret.administrator)
                        ),
                        input.Session,
                        input.CancellationToken
                    )

                match loaded.Value with
                | :? ManagedSecretAdoptionSnapshot as credential -> return Ok { data with Adoption = Some credential }
                | :? ManagedSecretIdentityMismatch ->
                    return Error(DeclarationReplacementRequired() :> IDeclarationFailure)
                | :? ManagedSecretUnavailable ->
                    return PostgresPlanning.rejected PostgresDeclarationError.BootstrapCredentialUnavailable
                | :? ManagedSecretEncryptionUnavailable ->
                    return PostgresPlanning.rejected PostgresDeclarationError.BootstrapProtectionUnavailable
                | _ -> return invalidOp "Unsupported managed credential adoption outcome."
            | DeclarationPhase.Configure, Some current, Some placements when current.IsPrepared ->
                let request =
                    PostgresBootstrapRequests.create
                        { Cluster = current
                          Placement =
                            BootstrapSecretPlacement(
                                current.ResourceGroupId,
                                data.Catalog.Scope.IsolationScopeId,
                                placements.Items[0].DeploymentId
                            )
                          Capacity =
                            { Instances = PostgresDeclarations.instances input.Spec
                              Storage = input.Spec.Storage.SizeGb
                              ReplicationMode = PostgresDeclarations.replicationMode input.Spec } }

                let! loaded = readBootstrap.Invoke(request, input.Session, input.CancellationToken)

                match loaded.Value with
                | :? BootstrapSecretReady as ready -> return Ok { data with Bootstrap = Some ready }
                | :? BootstrapSecretInitialized as initialized when initialized.CredentialId = request.CredentialId ->
                    return! readManagedCredential input data current placements
                | :? BootstrapSecretInitialized ->
                    return PostgresPlanning.rejected PostgresDeclarationError.BootstrapCredentialUnavailable
                | :? BootstrapSecretUnavailable as unavailable ->
                    return Error({ Reason = unavailable.Reason }: PostgresSecretDeclarationRejected)
                | _ -> return invalidOp "Unsupported PostgreSQL bootstrap planning outcome."
            | DeclarationPhase.Configure, Some current, Some placements ->
                return! readManagedCredential input data current placements
            | _ -> return Ok data
        }

    let read input =
        readScope input
        |> PostgresPlanning.bind (readCurrent input)
        |> PostgresPlanning.bind (readTarget input)
        |> PostgresPlanning.bind (readCompute input)
        |> PostgresPlanning.bind (readStorage input)
        |> PostgresPlanning.bind (checkIdentity input)
        |> PostgresPlanning.bind (checkCapacity input)
        |> PostgresPlanning.bind (readCredential input)

    member _.LoadCurrentPlacementAsync(tenantId: string, name: string, session: IClientSessionHandle, ct) =
        task {
            let! current = clusters.Find(session, PostgresFilters.byName tenantId name).FirstOrDefaultAsync(ct)

            if isNull (box current) then
                return null
            else
                let! loaded =
                    loadPlacements.Invoke(
                        ResourceDeploymentPlanningRequest(tenantId, PostgresResourceDeployment.ResourceType, current.Id),
                        session,
                        ct
                    )

                match loaded.Value with
                | :? ResourceDeploymentPlanningSnapshot as placements when placements.Items.Count = 1 ->
                    return placements.Items[0]
                | _ -> return null
        }

    member _.ReadAsync(operation: GitOperationInput, session: IClientSessionHandle, ct: CancellationToken) =
        read
            { TenantId = operation.Context.TenantId
              ResourceId = operation.ResourceId
              Declaration = operation.Declaration
              Phase = operation.Phase
              Resolve =
                fun kind name ->
                    git.ResolveAcceptedAsync(
                        ResolveAcceptedGitReferenceRequest(
                            operation.Context,
                            operation.ResourceId,
                            ResourceAddress(kind, name)
                        ),
                        session,
                        ct
                    )
              Spec = DeclarationJson.Read<PostgresDeclaration> operation.Declaration.Spec
              Session = session
              CancellationToken = ct }

    member _.ReadAdoptionAsync
        (request: PreviewLifecycleAdoptionRequest, session: IClientSessionHandle, ct: CancellationToken)
        =
        read
            { TenantId = request.TenantId
              ResourceId = request.ResourceId
              Declaration = request.Declaration
              Phase = DeclarationPhase.Configure
              Resolve =
                fun kind name ->
                    Task.FromResult(
                        request.References
                        |> Seq.tryFind (fun reference -> reference.Address = ResourceAddress(kind, name))
                        |> Option.map _.ResourceId
                        |> Option.defaultValue null
                    )
              Spec = DeclarationJson.Read<PostgresDeclaration> request.Declaration.Spec
              Session = session
              CancellationToken = ct }
