// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Declarations

open System
open System.Linq
open System.Collections.Generic
open System.Security.Cryptography
open System.Text.Json
open System.Threading
open Microsoft.Extensions.Options
open MongoDB.Driver
open Pole.Features.GitOps.Contracts
open Pole.Features.GitOps.Primitives
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Application.Commands
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Mongo
open Pole.Features.Postgres.Application.ManagedDatabases
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceConnections.Contracts
open Pole.Features.ResourceDeployments.Contracts
open Pole.Mediator
open Pole.Retention

type PostgresDeclarationLifecycle
    (
        resources: IMongoCollection<PostgresCluster>,
        loadPlacements: LoadResourceDeploymentPlanningSnapshot,
        guard: IGitLifecyclePlanGuard,
        loadCascade: LoadResourceConnectionCascadePlanning,
        databaseGuard: PostgresManagedDatabaseGuard,
        mediator: IMediator,
        settings: IOptions<DeletedResourceSettings>
    ) =

    /// The name and the volumes of a deleted cluster are free only after its erasure, so the rest of a plan waits for it.
    let erasure (current: PostgresCluster) =
        let retention = settings.Value.Retention

        match current.Lifecycle with
        | :? PurgingPostgresClusterLifecycle -> null
        | :? DeletingPostgresClusterLifecycle as deleting ->
            GitLifecycleErasure(retention, deleting.DeletionDeadlineUtc)
        | _ -> GitLifecycleErasure retention

    let placementVersions (item: ResourceDeploymentPlanningItem) =
        [| DeclarationDocumentVersion(
               ResourceDeploymentVersionKeys.DesiredGeneration(item.DeploymentId),
               item.DesiredGeneration
           )
           DeclarationDocumentVersion(
               ResourceDeploymentVersionKeys.ResourceRevision(item.DeploymentId),
               item.ResourceRevision
           ) |]

    /// The stop and the erasure of a deleted cluster move its placement, so then only the cluster itself identifies the
    /// reviewed state.
    let versions (current: PostgresCluster) (placements: LoadResourceDeploymentPlanningSnapshotOutcome) =
        DeclarationVersionToken(
            [| DeclarationDocumentVersion(
                   DeclarationVersionKeys.Resource(PostgresDeclarations.Kind, current.Id),
                   current.Revision
               )
               DeclarationDocumentVersion(
                   DeclarationVersionKeys.PlanningFence(PostgresDeclarations.Kind, current.Id),
                   current.PlanningFence
               )
               match placements.Value with
               | :? ResourceDeploymentPlanningSnapshot as placed when not current.IsDeleted ->
                   for item in placed.Items do
                       yield! placementVersions item
               | _ -> () |]
        )

    let same (left: DeclarationVersionToken) (right: DeclarationVersionToken) =
        left.Documents
            .OrderBy(fun item -> item.DocumentId)
            .SequenceEqual(right.Documents.OrderBy(fun item -> item.DocumentId))

    /// The connections that the approved plan removes or replaces. The plan may remove those of other resources too.
    let approvedConnections (scope: GitLifecycleApprovedScope) =
        scope.Resources
        |> Seq.filter (fun item ->
            item.Resource.Address.Kind = "ResourceConnection"
            && (item.Action = GitLifecycleAction.Remove || item.Action = GitLifecycleAction.Replace))
        |> Seq.map (fun (item: GitLifecycleApprovedResource) ->
            ResourceConnectionPlanningVersion.FromDocuments(
                item.Resource.ResourceId,
                item.Expected.Documents.ToDictionary((fun value -> value.DocumentId), (fun value -> value.Revision))
            )
            |> Option.ofObj
            |> Option.defaultWith (fun () -> invalidOp "An approved connection requires its exact planning version."))
        |> Seq.toArray

    let refused error =
        match error with
        | PostgresCommandError.Declined _
        | PostgresCommandError.Conflict(_, PostgresMutationConflictReason.GitOwnedConfiguration) ->
            RemoveLifecycleResourceOutcome(StaleGitExecution())
        | PostgresCommandError.Conflict(_, PostgresMutationConflictReason.SecretBindingsRequireRemoval)
        | PostgresCommandError.Conflict(_, PostgresMutationConflictReason.ManagedDatabaseDependency) ->
            RemoveLifecycleResourceOutcome(DeclarationReadBlocked(GitLifecycleDependencyRetained()))
        | PostgresCommandError.DeletionPlacementMissing _ ->
            RemoveLifecycleResourceOutcome(PostgresDeclarations.blocked PostgresDeclarationError.PlacementUnavailable)
        | PostgresCommandError.Placement error when (error.Value :? ResourceDeploymentPlacementUnavailable) ->
            RemoveLifecycleResourceOutcome(PostgresDeclarations.blocked PostgresDeclarationError.PlacementUnavailable)
        | PostgresCommandError.Conflict _
        | PostgresCommandError.Placement _
        | PostgresCommandError.NameNotFound _
        | PostgresCommandError.RevisionChanged _
        | PostgresCommandError.ConnectionsNotConfirmed _ ->
            RemoveLifecycleResourceOutcome(DeclarationPreconditionsChanged())
        | PostgresCommandError.Quota _ ->
            RemoveLifecycleResourceOutcome(PostgresDeclarations.blocked PostgresDeclarationError.QuotaUnavailable)
        // Only a creation or a change has these answers.
        // Only a user gets the list of the owners.
        | PostgresCommandError.KeptByManagedDatabases _
        | PostgresCommandError.ClusterDeleting _
        | PostgresCommandError.SynchronousHaRequired _
        | PostgresCommandError.StorageShrinkUnsupported _
        | PostgresCommandError.ComputeRuntimeClassUnsupported
        | PostgresCommandError.ReferenceUnavailable _
        | PostgresCommandError.Compute _
        | PostgresCommandError.Storage _
        | PostgresCommandError.Creation _
        | PostgresCommandError.BootstrapSecretUnavailable _
        | PostgresCommandError.BootstrapSecretChanged
        | PostgresCommandError.BootstrapProtectionUnavailable
        | PostgresCommandError.BootstrapValuesTooLarge
        | PostgresCommandError.RestoreUnavailable _
        | PostgresCommandError.EraseUnavailable _ ->
            RemoveLifecycleResourceOutcome(PostgresDeclarations.blocked PostgresDeclarationError.UnexpectedOperation)

    member _.ReadAsync(request: ReadLifecycleResourceRequest, session: IClientSessionHandle, ct: CancellationToken) =
        task {
            let! current =
                resources
                    .Find(session, PostgresFilters.byId request.TenantId request.Resource.ResourceId)
                    .FirstOrDefaultAsync(ct)

            if isNull (box current) then
                return ReadLifecycleResourceOutcome(GitLifecycleResourceAbsent())
            elif
                request.Resource.Address.Kind <> PostgresDeclarations.Kind
                || current.Name <> request.Resource.Address.Name
            then
                return ReadLifecycleResourceOutcome(DeclarationReadBlocked(DeclarationIdentityChanged()))
            else
                let! placements =
                    loadPlacements.Invoke(
                        ResourceDeploymentPlanningRequest(
                            request.TenantId,
                            PostgresResourceDeployment.ResourceType,
                            current.Id
                        ),
                        session,
                        ct
                    )

                let! databaseOwners =
                    databaseGuard.LiveOwnersAsync(request.TenantId, current.Id, session, ct)

                let presence =
                    if current.IsDeleted then
                        GitLifecyclePresence.Deleting
                    else
                        GitLifecyclePresence.Active

                return
                    ReadLifecycleResourceOutcome(
                        GitLifecycleResourceSnapshot(
                            request.Resource,
                            versions current placements,
                            presence,
                            GitLifecycleProtection.ProtectedData,
                            GitLifecycleVersionSemantics.ManagedConfiguration,
                            RetainedBy = (databaseOwners |> Array.map _.ResourceId),
                            Erasure = erasure current
                        )
                    )
        }

    member this.RemoveAsync
        (request: RemoveLifecycleResourceRequest, session: IClientSessionHandle, ct: CancellationToken)
        =
        task {
            let! read =
                this.ReadAsync(ReadLifecycleResourceRequest(request.Authority.TenantId, request.Resource), session, ct)

            match read.Value with
            | :? GitLifecycleResourceAbsent -> return RemoveLifecycleResourceOutcome(GitLifecycleResourceRemoved())
            | :? DeclarationReadBlocked as blocked -> return RemoveLifecycleResourceOutcome(blocked)
            | :? GitLifecycleResourceSnapshot as snapshot when snapshot.RetainedBy.Count > 0 ->
                return RemoveLifecycleResourceOutcome(DeclarationReadBlocked(GitLifecycleDependencyRetained()))
            | :? GitLifecycleResourceSnapshot as snapshot when not (same snapshot.Version request.Expected) ->
                return RemoveLifecycleResourceOutcome(DeclarationPreconditionsChanged())
            | :? GitLifecycleResourceSnapshot as snapshot ->
                let! approved = guard.ReadScopeAsync(request.Authority, session, ct)

                match approved.Value with
                | :? StaleGitExecution as stale -> return RemoveLifecycleResourceOutcome(stale)
                | :? GitLifecycleApprovedScope as scope ->
                    let reviewed = approvedConnections scope

                    let! affected =
                        loadCascade.Invoke(
                            LoadResourceConnectionCascadePlanningRequest(
                                request.Authority.TenantId,
                                PostgresResourceDeployment.ResourceType,
                                request.Resource.ResourceId
                            ),
                            session,
                            ct
                        )

                    if
                        snapshot.Presence <> GitLifecyclePresence.Deleting
                        && affected |> Seq.exists (fun item -> not (Array.contains item reviewed))
                    then
                        return RemoveLifecycleResourceOutcome(DeclarationReadBlocked(GitLifecycleApprovalStale()))
                    else
                        let command: DeletePostgres =
                            { TenantId = request.Authority.TenantId
                              Name = request.Resource.Address.Name
                              ExpectedVersions = None
                              ConfirmedConnections = None
                              Accepted =
                                Some
                                    { ClusterId = request.Resource.ResourceId
                                      Connections = affected } }

                        let! sent = mediator.Send(command, ct)

                        return
                            match sent.Value with
                            | :? PostgresCommandOutcome as outcome ->
                                match outcome with
                                | PostgresCommandSaved _ ->
                                    RemoveLifecycleResourceOutcome(GitLifecycleRemovalRequested())
                                | PostgresCommandRefused error -> refused error
                            // The removal's actor covers exactly this command, so the pipeline has no reason to refuse it.
                            | :? PipelineRejected ->
                                RemoveLifecycleResourceOutcome(
                                    PostgresDeclarations.blocked PostgresDeclarationError.UnexpectedOperation
                                )
                            | _ -> invalidOp "Unsupported PostgreSQL command result."
                | _ -> return invalidOp "Unsupported PostgreSQL lifecycle scope outcome."
            | _ -> return invalidOp "Unsupported PostgreSQL lifecycle read outcome."
        }

    member _.ReadDependenciesAsync
        (request: ReadLifecycleDependenciesRequest, session: IClientSessionHandle, ct: CancellationToken)
        =
        task {
            let result = ResizeArray<GitLifecycleDependency>()

            if
                request.Resource.Address.Kind = "ResourceGroup"
                || request.Resource.Address.Kind = "IsolationScope"
            then
                let! current =
                    resources
                        .Find(session, PostgresFilters.visibleToTenant request.TenantId)
                        .SortBy(fun item -> item.Id)
                        .ToListAsync(ct)

                for item in current do
                    let! placements =
                        loadPlacements.Invoke(
                            ResourceDeploymentPlanningRequest(
                                request.TenantId,
                                PostgresResourceDeployment.ResourceType,
                                item.Id
                            ),
                            session,
                            ct
                        )

                    let selected =
                        if request.Resource.Address.Kind = "ResourceGroup" then
                            item.ResourceGroupId = request.Resource.ResourceId
                        else
                            match placements.Value with
                            | :? ResourceDeploymentPlanningSnapshot as placed ->
                                placed.Items
                                |> Seq.exists (fun value -> value.IsolationScopeId = request.Resource.ResourceId)
                            | _ -> false

                    if selected then
                        result.Add(
                            GitLifecycleDependency(
                                GitLifecycleResourceReference(
                                    ResourceAddress(PostgresDeclarations.Kind, item.Name),
                                    item.Id
                                ),
                                request.Resource,
                                versions item placements
                            )
                        )

            return result :> IReadOnlyList<GitLifecycleDependency>
        }

    member this.FenceDependenciesAsync
        (request: FenceLifecycleDependenciesRequest, session: IClientSessionHandle, ct: CancellationToken)
        =
        task {
            let! current =
                this.ReadDependenciesAsync(
                    ReadLifecycleDependenciesRequest(request.TenantId, request.Resource),
                    session,
                    ct
                )

            let matches =
                current.Count = request.Expected.Count
                && (current
                    |> Seq.forall (fun item ->
                        request.Expected
                        |> Seq.exists (fun expected ->
                            expected.Dependent = item.Dependent
                            && expected.Target = item.Target
                            && same expected.Version item.Version)))

            if not matches then
                return FenceDeclarationOutcome(DeclarationPreconditionsChanged())
            else
                let mutable fenced = true

                for item in current do
                    let! root =
                        resources
                            .Find(session, PostgresFilters.byId request.TenantId item.Dependent.ResourceId)
                            .SingleAsync(ct)

                    let! result =
                        resources.UpdateOneAsync(
                            session,
                            PostgresFilters.atRevision root,
                            Builders<PostgresCluster>.Update.Inc((fun value -> value.PlanningFence), 1L),
                            cancellationToken = ct
                        )

                    if result.ModifiedCount <> 1L then
                        fenced <- false

                return
                    if fenced then
                        FenceDeclarationOutcome(DeclarationFenced())
                    else
                        FenceDeclarationOutcome(DeclarationPreconditionsChanged())
        }
