// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using System.Text.Json;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Quotas.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Lifecycle;
using Pole.Features.RedisServices.Application.Mongo;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Mediator;
using static Pole.Features.RedisServices.Application.Declarations.RedisDeclarations;
using static Pole.Features.RedisServices.Application.Declarations.RedisPlanning;

namespace Pole.Features.RedisServices.Application.Declarations;

internal sealed class RedisDeclarationLifecycle(
    IMongoCollection<Redis> resources,
    LoadResourceDeploymentPlanningSnapshot loadPlacements,
    IGitLifecyclePlanGuard lifecycleGuard,
    LoadResourceConnectionCascadePlanning loadCascade,
    IMediator mediator
)
{
    public string DependencyOwner => "RedisServices";

    public async Task<ReadLifecycleResourceOutcome> ReadLifecycleAsync(
        ReadLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var current = await resources.Find(session, RedisFilters.ById(request.TenantId, request.Resource.ResourceId))
            .FirstOrDefaultAsync(ct);
        if (current is null)
            return new GitLifecycleResourceAbsent();
        if (request.Resource.Address.Kind != Kind || current.Name != request.Resource.Address.Name)
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());

        var placements = await loadPlacements(
            new ResourceDeploymentPlanningRequest(request.TenantId, RedisResourceDeployment.ResourceType, current.Id),
            session,
            ct);
        return new GitLifecycleResourceSnapshot(
            request.Resource,
            LifecycleVersions(current, placements),
            current.Lifecycle is DeletingRedisLifecycle ? GitLifecyclePresence.Deleting : GitLifecyclePresence.Active,
            GitLifecycleProtection.ProtectedData,
            GitLifecycleVersionSemantics.ManagedConfiguration);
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
                RedisResourceDeployment.ResourceType,
                request.Resource.ResourceId),
            session,
            ct);
        if (snapshot.Presence != GitLifecyclePresence.Deleting && affected.Any(item => !connections.Contains(item)))
            return new DeclarationReadBlocked(new GitLifecycleApprovalStale());

        return await mediator.Send(
                new DeleteRedis(
                    request.Authority.TenantId,
                    request.Resource.Address.Name,
                    Accepted: new AcceptedRedisRemoval(request.Resource.ResourceId, affected)),
                ct) switch
            {
                RedisCommandOutcome outcome => outcome switch
                {
                    RedisSaved => new GitLifecycleRemovalRequested(),
                    RedisCommandError error => Refused(error),
                },
                // The removal's actor covers exactly this command, so the pipeline has no reason to refuse it.
                PipelineRejected => Blocked(RedisDeclarationError.UnexpectedOperation),
            };
    }

    private static RemoveLifecycleResourceOutcome Refused(RedisCommandError error) => error switch
    {
        ActorDeclined or RedisGitOwnedConfiguration => new StaleGitExecution(),
        RedisSecretBindingRemovalRequired => new DeclarationReadBlocked(new GitLifecycleDependencyRetained()),
        ResourceDeploymentMutationError { Value: ResourceDeploymentPlacementUnavailable }
            or RedisDeletionResourceDeploymentMissing => Blocked(RedisDeclarationError.PlacementUnavailable),
        RedisNameNotFound or RedisRevisionChanged or RedisDeletionConflict or RedisConnectionsNotConfirmed
            or ResourceDeploymentMutationError => new DeclarationPreconditionsChanged(),
        // Only a creation or a change has these answers.
        RedisServiceNameAlreadyExists or RedisReferenceUnavailable or DeploymentTargetNewWorkloadAdmissionError
            or ComputeProfileResolutionError or StorageProfileResolutionError or ResourceRegistrationMutationError
            or CreateResourceDeploymentError or RedisUpdateConflict or RedisUpdateUnavailable
            or RedisStorageProfileChangeNotAllowed or RedisStorageResizeUnsupported
            or QuotaExecutionError => Blocked(RedisDeclarationError.UnexpectedOperation),
    };

    public async Task<IReadOnlyList<GitLifecycleDependency>> ReadDependenciesAsync(
        ReadLifecycleDependenciesRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (request.Resource.Address.Kind is not ("ResourceGroup" or "IsolationScope"))
            return [];
        var filter = RedisFilters.LifecycleDependencies(
            request.TenantId,
            request.Resource.Address.Kind == "ResourceGroup" ? request.Resource.ResourceId : null);
        var current = await resources.Find(session, filter).SortBy(item => item.Id).ToListAsync(ct);
        var result = new List<GitLifecycleDependency>();
        foreach (var item in current)
        {
            var placements = await loadPlacements(
                new ResourceDeploymentPlanningRequest(request.TenantId, RedisResourceDeployment.ResourceType, item.Id),
                session,
                ct);
            if (request.Resource.Address.Kind == "IsolationScope" &&
                (placements is not ResourceDeploymentPlanningSnapshot found || !found.Items.Any(placement =>
                    placement.IsolationScopeId == request.Resource.ResourceId)))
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
            var root = await resources.Find(session, RedisFilters.ById(request.TenantId, item.Dependent.ResourceId))
                .SingleAsync(ct);
            if ((await resources.UpdateOneAsync(
                    session,
                    RedisFilters.AtPlanningVersion(root),
                    Builders<Redis>.Update.Inc(value => value.PlanningFence, 1),
                    cancellationToken: ct)).ModifiedCount != 1)
                return new DeclarationPreconditionsChanged();
        }

        return new DeclarationFenced();
    }

    private static DeclarationVersionToken LifecycleVersions(
        Redis resource,
        LoadResourceDeploymentPlanningSnapshotOutcome placements) => new(
    [
        new DeclarationDocumentVersion(DeclarationVersionKeys.Resource(Kind, resource.Id), resource.Revision),
        new DeclarationDocumentVersion(DeclarationVersionKeys.PlanningFence(Kind, resource.Id), resource.PlanningFence),
        .. placements is ResourceDeploymentPlanningSnapshot found
            ? found.Items.SelectMany(item => LifecyclePlacementVersions(item, resource))
            : [],
    ]);

    private static IReadOnlyList<DeclarationDocumentVersion> LifecyclePlacementVersions(
        ResourceDeploymentPlanningItem item,
        Redis resource)
    {
        if (resource.Lifecycle is not DeletingRedisLifecycle || item.State != ResourceDeploymentPlanningState.Deleting)
            return
            [
                new DeclarationDocumentVersion(
                    ResourceDeploymentVersionKeys.DesiredGeneration(item.DeploymentId),
                    item.DesiredGeneration),
                new DeclarationDocumentVersion(
                    ResourceDeploymentVersionKeys.ResourceRevision(item.DeploymentId),
                    item.ResourceRevision),
            ];
        var intent = new
        {
            item.ResourceGroupId,
            item.IsolationScopeId,
            item.DeploymentTargetId,
            item.FixedReplicas,
            compute = new
            {
                item.Compute.ComputeProfileId,
                configuration = ComputeProjection(item.Compute),
            },
            item.Storage,
            ingress = item.Ingress is { } ingress
                ? new
                {
                    ingress.IngressClassName,
                    ingress.ClusterIssuerName,
                    ingress.PublicBaseDomain,
                    hostnames = ingress.Hostnames.Order(StringComparer.Ordinal),
                }
                : null,
            ownerGroupId = resource.ResourceGroupId,
            resource.Spec,
            tags = resource.Tags.Order(StringComparer.Ordinal),
            item.DeploymentTargetConfigurationRevision,
            item.DesiredGeneration,
            item.ResourceRevision,
        };
        var hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(intent)));
        return
        [
            new DeclarationDocumentVersion(
                ResourceDeploymentVersionKeys.DeleteIntent(item.DeploymentId, hash),
                item.DesiredGeneration),
        ];
    }

    private static bool SameLifecycleVersions(DeclarationVersionToken left, DeclarationVersionToken right) => left
        .Documents
        .OrderBy(item => item.DocumentId, StringComparer.Ordinal)
        .SequenceEqual(right.Documents.OrderBy(item => item.DocumentId, StringComparer.Ordinal));

    public async Task<IReadOnlyList<string>> ReadLifecycleWarningsAsync(
        ReadLifecycleWarningsRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("Lifecycle warning reads require an active transaction.");

        if (request.Action is not (GitLifecycleAction.Remove or GitLifecycleAction.Replace) || !await resources
                .Find(session, RedisFilters.ById(request.TenantId, request.ResourceId))
                .AnyAsync(cancellationToken))
            return [];

        // RedisInKubernetes requests native PVC deletion through StatefulSet WhenDeleted=Delete.
        return ["RedisPersistentVolumeClaimsDeleted", "PersistentVolumeReclaimPolicyDeterminesDataRetention"];
    }
}
