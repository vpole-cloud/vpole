// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Postgres.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Secrets.Contracts;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Mediator;
using Pole.Retention;
using static Pole.Features.SeaweedFS.Application.Declarations.SeaweedFSDeclarations;

namespace Pole.Features.SeaweedFS.Application.Declarations;

/// <summary>
/// Removing a declaration starts the same retained deletion as the console: access closes, the data is kept until the
/// deletion deadline and the retention job purges it.
/// </summary>
internal sealed class SeaweedFSDeclarationLifecycle(
    IMongoCollection<SeaweedFSService> resources,
    LoadResourceDeploymentPlanningSnapshot loadPlacements,
    IGitLifecyclePlanGuard lifecycleGuard,
    LoadResourceConnectionCascadePlanning loadCascade,
    IMediator mediator,
    IOptions<DeletedResourceSettings> settings
)
{
    public const string RetainedUntilDeadlineWarning = "SeaweedFSDataRetainedUntilDeletionDeadline";
    public const string PurgeDeletesDataWarning = "SeaweedFSPurgeDeletesBucketsAndVolumes";

    public async Task<ReadLifecycleResourceOutcome> ReadLifecycleAsync(
        ReadLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var current = await resources
            .Find(session, SeaweedFSFilters.ById(request.TenantId, request.Resource.ResourceId))
            .FirstOrDefaultAsync(ct);
        if (current is null || current.Lifecycle is DeletedSeaweedFSLifecycle)
            return new GitLifecycleResourceAbsent();
        if (request.Resource.Address.Kind != Kind || current.Name != request.Resource.Address.Name)
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());

        var placements = await loadPlacements(
            new ResourceDeploymentPlanningRequest(request.TenantId, ResourceType, current.Id),
            session,
            ct);
        return new GitLifecycleResourceSnapshot(
            request.Resource,
            LifecycleVersions(current, placements),
            IsRemoving(current) ? GitLifecyclePresence.Deleting : GitLifecyclePresence.Active,
            GitLifecycleProtection.ProtectedData,
            GitLifecycleVersionSemantics.ManagedConfiguration,
            Erasure: current.Lifecycle switch
            {
                PurgingSeaweedFSLifecycle => null,
                DeletingSeaweedFSLifecycle deleting => new GitLifecycleErasure(
                    settings.Value.Retention,
                    deleting.DeletionDeadlineUtc),
                _ => new GitLifecycleErasure(settings.Value.Retention),
            });
    }

    public async Task<RemoveLifecycleResourceOutcome> RemoveAsync(
        RemoveLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var read = await ReadLifecycleAsync(
            new ReadLifecycleResourceRequest(request.Authority.TenantId, request.Resource),
            session,
            ct);
        if (read is GitLifecycleResourceAbsent)
            return new GitLifecycleResourceRemoved();
        if (read is DeclarationReadBlocked blocked)
            return blocked;
        var snapshot = (GitLifecycleResourceSnapshot)read.Value;
        if (!SameLifecycleVersions(snapshot.Version, request.Expected))
            return new DeclarationPreconditionsChanged();
        var scope = await lifecycleGuard.ReadScopeAsync(request.Authority, session, ct);
        if (scope is StaleGitExecution stale)
            return stale;
        var connections = ((GitLifecycleApprovedScope)scope.Value).Resources
            .Where(item => item.Resource.Address.Kind == "ResourceConnection" &&
                item.Action is GitLifecycleAction.Remove or GitLifecycleAction.Replace)
            .Select(item => ResourceConnectionPlanningVersion.FromDocuments(
                item.Resource.ResourceId,
                item.Expected!.Documents.ToDictionary(
                    value => value.DocumentId,
                    value => value.Revision,
                    StringComparer.Ordinal)))
            .ToArray();
        if (connections.Any(item => item is null))
            return new DeclarationReadBlocked(new GitLifecycleApprovalStale());
        // The approved plan may remove connections of other resources too; the command gets those of this one.
        var affected = await loadCascade(
            new LoadResourceConnectionCascadePlanningRequest(
                request.Authority.TenantId,
                ResourceType,
                request.Resource.ResourceId),
            session,
            ct);
        if (snapshot.Presence != GitLifecyclePresence.Deleting && affected.Any(item => !connections.Contains(item)))
            return new DeclarationReadBlocked(new GitLifecycleApprovalStale());

        return await mediator.Send(
                new DeleteSeaweedFS(
                    request.Authority.TenantId,
                    request.Resource.Address.Name,
                    Accepted: new AcceptedSeaweedFSRemoval(request.Resource.ResourceId, affected)),
                ct) switch
            {
                SeaweedFSCommandOutcome outcome => outcome switch
                {
                    SeaweedFSSaved => new GitLifecycleRemovalRequested(),
                    SeaweedFSCommandError error => Refused(error),
                },
                // The removal's actor covers exactly this command, so the pipeline has no reason to refuse it.
                PipelineRejected => Blocked(SeaweedFSDeclarationError.UnexpectedOperation),
            };
    }

    private static RemoveLifecycleResourceOutcome Refused(SeaweedFSCommandError error) => error switch
    {
        ActorDeclined or SeaweedFSGitOwnedConfiguration => new StaleGitExecution(),
        ResourceDeploymentMutationError { Value: ResourceDeploymentPlacementUnavailable } => Blocked(
            SeaweedFSDeclarationError.PlacementUnavailable),
        SeaweedFSNameNotFound or SeaweedFSRevisionChanged or SeaweedFSUpdateConflict or SeaweedFSConnectionsNotConfirmed
            or ResourceDeploymentMutationError => new DeclarationPreconditionsChanged(),
        // Only a creation, a change, a restore or an erasure has these answers.
        SeaweedFSServiceNameAlreadyExists or SeaweedFSReferenceUnavailable or SeaweedFSRuntimeClassUnsupported
            or DeploymentTargetNewWorkloadAdmissionError or ComputeProfileResolutionError
            or StorageProfileResolutionError or ResourceRegistrationMutationError or CreateResourceDeploymentError
            or PostgresManagedDatabaseUnavailable or PostgresManagedDatabaseIneligible or PostgresManagedDatabaseChanged
            or PostgresManagedDatabaseProtectionUnavailable or ManagedSecretEncryptionUnavailable
            or ManagedSecretReferenceRejected or ManagedSecretChanged or ManagedSecretUnavailable
            or SeaweedFSUpdateUnavailable or SeaweedFSRestoreUnavailable or SeaweedFSEraseUnavailable
            or SeaweedFSFixedFieldChanged
            or QuotaExecutionError => Blocked(SeaweedFSDeclarationError.UnexpectedOperation),
    };

    /// <summary>Groups, isolation scopes and metadata clusters cannot be removed while an instance depends on them.</summary>
    public async Task<IReadOnlyList<GitLifecycleDependency>> ReadDependenciesAsync(
        ReadLifecycleDependenciesRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var kind = request.Resource.Address.Kind;
        if (kind is not ("ResourceGroup" or "IsolationScope" or "PostgresCluster"))
            return [];
        var filter = SeaweedFSFilters.LifecycleDependencies(
            request.TenantId,
            kind == "ResourceGroup" ? request.Resource.ResourceId : null);
        var current = await resources.Find(session, filter).SortBy(item => item.Id).ToListAsync(ct);
        var result = new List<GitLifecycleDependency>();
        foreach (var item in current)
        {
            if (kind == "PostgresCluster" && SeaweedFSPlanning.MetadataPostgresId(item) != request.Resource.ResourceId)
                continue;
            var placements = await loadPlacements(
                new ResourceDeploymentPlanningRequest(request.TenantId, ResourceType, item.Id),
                session,
                ct);
            if (kind == "IsolationScope" && (placements is not ResourceDeploymentPlanningSnapshot found ||
                    !found.Items.Any(placement => placement.IsolationScopeId == request.Resource.ResourceId)))
                continue;
            result.Add(
                new GitLifecycleDependency(
                    new GitLifecycleResourceReference(new ResourceAddress(Kind, item.Name), item.Id),
                    request.Resource,
                    LifecycleVersions(item, placements)));
        }

        return result;
    }

    public async Task<FenceDeclarationOutcome> FenceDependenciesAsync(
        FenceLifecycleDependenciesRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var current = await ReadDependenciesAsync(
            new ReadLifecycleDependenciesRequest(request.TenantId, request.Resource),
            session,
            ct);
        if (current.Count != request.Expected.Count || current.Any(item => !request.Expected.Any(expected =>
                expected.Dependent == item.Dependent && expected.Target == item.Target &&
                SameLifecycleVersions(item.Version, expected.Version))))
            return new DeclarationPreconditionsChanged();
        foreach (var item in current)
        {
            var root = await resources.Find(session, SeaweedFSFilters.ById(request.TenantId, item.Dependent.ResourceId))
                .SingleAsync(ct);
            if ((await resources.UpdateOneAsync(
                    session,
                    SeaweedFSFilters.AtRevision(root),
                    Builders<SeaweedFSService>.Update.Inc(value => value.PlanningFence, 1),
                    cancellationToken: ct)).ModifiedCount != 1)
                return new DeclarationPreconditionsChanged();
        }

        return new DeclarationFenced();
    }

    public async Task<IReadOnlyList<string>> ReadLifecycleWarningsAsync(
        ReadLifecycleWarningsRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("Lifecycle warning reads require an active transaction.");

        if (request.Action is not (GitLifecycleAction.Remove or GitLifecycleAction.Replace) || !await resources.Find(
                    session,
                    SeaweedFSFilters.ById(request.TenantId, request.ResourceId))
                .AnyAsync(ct))
            return [];

        return
        [
            RetainedUntilDeadlineWarning, PurgeDeletesDataWarning,
            "PersistentVolumeReclaimPolicyDeterminesDataRetention"
        ];
    }

    private static bool IsRemoving(SeaweedFSService service) =>
        service.Lifecycle is DeletingSeaweedFSLifecycle or PurgingSeaweedFSLifecycle;

    /// <summary>
    /// While deletion progresses the retention job advances the placement; only the instance document identifies the
    /// reviewed state.
    /// </summary>
    private static DeclarationVersionToken LifecycleVersions(
        SeaweedFSService resource,
        LoadResourceDeploymentPlanningSnapshotOutcome placements) => new(
    [
        new DeclarationDocumentVersion(DeclarationVersionKeys.Resource(Kind, resource.Id), resource.Revision),
        new DeclarationDocumentVersion(DeclarationVersionKeys.PlanningFence(Kind, resource.Id), resource.PlanningFence),
        .. !IsRemoving(resource) && placements is ResourceDeploymentPlanningSnapshot found
            ? found.Items.SelectMany(item => new[]
            {
                new DeclarationDocumentVersion(
                    ResourceDeploymentVersionKeys.DesiredGeneration(item.DeploymentId),
                    item.DesiredGeneration),
                new DeclarationDocumentVersion(
                    ResourceDeploymentVersionKeys.ResourceRevision(item.DeploymentId),
                    item.ResourceRevision),
            })
            : [],
    ]);

    private static bool SameLifecycleVersions(DeclarationVersionToken left, DeclarationVersionToken right) => left
        .Documents
        .OrderBy(item => item.DocumentId, StringComparer.Ordinal)
        .SequenceEqual(right.Documents.OrderBy(item => item.DocumentId, StringComparer.Ordinal));
}
