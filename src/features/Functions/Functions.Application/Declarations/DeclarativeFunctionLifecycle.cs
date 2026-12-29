// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Mongo;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Mediator;
using Pole.Workloads;
using static Pole.Features.Functions.Application.Declarations.FunctionDeclarations;

namespace Pole.Features.Functions.Application.Declarations;

public sealed record FunctionLifecycleDeploymentRejected(
    ResourceDeploymentMutationError Error
) : IDeclarationFailure;

internal sealed class FunctionDeclarationLifecycle(
    IMongoCollection<FunctionApp> resources,
    IMongoCollection<FunctionRevision> revisions,
    IMongoCollection<FunctionRouteBinding> routes,
    LoadResourceDeploymentPlanningSnapshot loadPlacements,
    FenceResourceDeploymentPlanningSnapshot fencePlacements,
    IGitLifecyclePlanGuard lifecycleGuard,
    LoadResourceConnectionCascadePlanning loadCascadePlanning,
    IMediator mediator
)
{
    public ResourceTypeId ResourceType => FunctionResourceDeployment.ResourceType;


    public string DependencyOwner => "Functions";

    public async Task<ReadLifecycleResourceOutcome> ReadLifecycleAsync(
        ReadLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var current = await resources
            .Find(session, FunctionAppFilters.ByTenantAndId(request.TenantId, request.Resource.ResourceId))
            .FirstOrDefaultAsync(cancellationToken);
        if (current is null)
            return new GitLifecycleResourceAbsent();
        if (request.Resource.Address.Kind != Kind || current.NormalizedName != request.Resource.Address.Name)
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());

        var state = await ReadLifecycleStateAsync(current, session, cancellationToken);
        return new GitLifecycleResourceSnapshot(
            request.Resource,
            new DeclarationVersionToken(LifecycleVersions(state)),
            current.DesiredState == FunctionAppDesiredState.Deleting
                ? GitLifecyclePresence.Deleting
                : GitLifecyclePresence.Active,
            GitLifecycleProtection.ConfigurationOnly,
            GitLifecycleVersionSemantics.ManagedConfiguration);
    }

    public async Task<RemoveLifecycleResourceOutcome> RemoveAsync(
        RemoveLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var tenant = request.Authority.TenantId;
        var current = await resources
            .Find(session, FunctionAppFilters.ByTenantAndId(tenant, request.Resource.ResourceId))
            .FirstOrDefaultAsync(cancellationToken);
        if (current is null)
            return new GitLifecycleResourceRemoved();
        if (request.Resource.Address.Kind != Kind || current.NormalizedName != request.Resource.Address.Name)
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());

        var state = await ReadLifecycleStateAsync(current, session, cancellationToken);
        if (!SameLifecycleVersions(LifecycleVersions(state), request.Expected.Documents))
            return new DeclarationPreconditionsChanged();
        var scope = await lifecycleGuard.ReadScopeAsync(request.Authority, session, cancellationToken);
        if (scope is StaleGitExecution stale)
            return stale;
        var approved = ((GitLifecycleApprovedScope)scope.Value).Resources;
        // Its connections may be gone already, so a removal that has begun is not reviewed again.
        var connections = current.DesiredState == FunctionAppDesiredState.Deleting
            ? []
            : await loadCascadePlanning(
                new LoadResourceConnectionCascadePlanningRequest(tenant, ResourceType, current.Id),
                session,
                cancellationToken);
        foreach (var connection in connections)
        {
            var reviewed = approved.SingleOrDefault(item => item.Resource.Address.Kind == "ResourceConnection" &&
                item.Resource.ResourceId == connection.ConnectionId &&
                item.Action is GitLifecycleAction.Remove or GitLifecycleAction.Replace);
            if (reviewed?.Expected is null)
                return new DeclarationReadBlocked(new GitLifecycleDependencyRetained());
            if (ResourceConnectionPlanningVersion.FromDocuments(
                    connection.ConnectionId,
                    reviewed.Expected.Documents.ToDictionary(item => item.DocumentId, item => item.Revision)) !=
                connection)
                return new DeclarationPreconditionsChanged();
        }

        return await mediator.Send(
                new DeleteFunctionApp(
                    tenant,
                    request.Resource.Address.Name,
                    Accepted: new AcceptedFunctionRemoval(current.Id, connections)),
                cancellationToken) switch
            {
                FunctionCommandOutcome outcome => outcome switch
                {
                    FunctionAppSaved => new GitLifecycleRemovalRequested(),
                    FunctionCommandError error => Refused(error),
                },
                // The removal's actor covers exactly this command, so the pipeline has no reason to refuse it.
                PipelineRejected => Blocked(FunctionDeclarationError.UnexpectedOperation),
            };
    }

    private static RemoveLifecycleResourceOutcome Refused(FunctionCommandError error) => error switch
    {
        ActorDeclined or FunctionAppGitOwnedConfiguration => new StaleGitExecution(),
        FunctionSecretBindingRemovalRequired => new DeclarationReadBlocked(new GitLifecycleDependencyRetained()),
        FunctionAppResourceDeploymentMissing => Blocked(FunctionDeclarationError.PlacementUnavailable),
        ResourceDeploymentMutationError rejected => new DeclarationReadBlocked(
            new FunctionLifecycleDeploymentRejected(rejected)),
        FunctionAppNameNotFound or FunctionAppVersionChanged or FunctionAppDeletionChanged
            or FunctionAppConnectionsNotConfirmed => new DeclarationPreconditionsChanged(),
        // Only a creation or a change has these answers.
        FunctionAppNameTaken or FunctionRouteTaken or FunctionReferenceUnavailable or FunctionSecretReferenceRejected
            or DeploymentTargetNewWorkloadAdmissionError or ComputeProfileResolutionError
            or ResourceRegistrationMutationError or CreateResourceDeploymentError or FunctionAppRevisionChanged
            or FunctionAppHasPendingRevision or FunctionAppIsDeleting or FunctionAppConfigurationUnavailable
            or QuotaExecutionError => Blocked(FunctionDeclarationError.UnexpectedOperation),
    };

    internal async Task<FunctionLifecycleState> ReadLifecycleStateAsync(
        FunctionApp current,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var route = await routes.Find(session, FunctionRouteBindingFilters.ByFunctionApp(current))
            .FirstOrDefaultAsync(cancellationToken);
        var referenced = new[] { current.ActiveRevisionId, current.PendingRevisionId }.OfType<string>().ToArray();
        var configuration = await revisions
            .Find(session, FunctionRevisionFilters.ReferencedConfiguration(current, referenced))
            .ToListAsync(cancellationToken);
        var placements = await loadPlacements(
            new ResourceDeploymentPlanningRequest(current.TenantId, ResourceType, current.Id),
            session,
            cancellationToken);
        return new FunctionLifecycleState(
            current,
            route,
            configuration,
            placements is ResourceDeploymentPlanningSnapshot found ? found.Items : []);
    }

    public async Task<IReadOnlyList<GitLifecycleDependency>> ReadDependenciesAsync(
        ReadLifecycleDependenciesRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var result = new List<GitLifecycleDependency>();
        using var cursor = await resources.Find(session, FunctionAppFilters.ByTenant(request.TenantId))
            .ToCursorAsync(cancellationToken);
        while (await cursor.MoveNextAsync(cancellationToken))
            foreach (var root in cursor.Current)
            {
                var state = await ReadLifecycleStateAsync(root, session, cancellationToken);
                var references = request.Resource.Address.Kind switch
                {
                    "ResourceGroup" => root.ResourceGroupId == request.Resource.ResourceId,
                    "IsolationScope" => state.Placements.Any(item =>
                        item.IsolationScopeId == request.Resource.ResourceId),
                    "Secret" => state.Configuration
                        .SelectMany(item => item.Spec.Configuration.SecretReferences.Values)
                        .Any(item => item.SecretId == request.Resource.ResourceId),
                    _ => false,
                };
                if (references)
                    result.Add(
                        new GitLifecycleDependency(
                            new GitLifecycleResourceReference(new ResourceAddress(Kind, root.NormalizedName), root.Id),
                            request.Resource,
                            new DeclarationVersionToken(LifecycleVersions(state))));
            }

        return result.OrderBy(item => item.Dependent.ResourceId, StringComparer.Ordinal).ToArray();
    }

    public async Task<FenceDeclarationOutcome> FenceDependenciesAsync(
        FenceLifecycleDependenciesRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var current = await ReadDependenciesAsync(
            new ReadLifecycleDependenciesRequest(request.TenantId, request.Resource),
            session,
            cancellationToken);
        if (current.Count != request.Expected.Count || current.Any(item => !request.Expected.Any(expected =>
                expected.Dependent == item.Dependent && expected.Target == item.Target && SameLifecycleVersions(
                    expected.Version.Documents,
                    item.Version.Documents))))
            return new DeclarationPreconditionsChanged();

        foreach (var dependency in current)
        {
            var root = await resources.Find(
                    session,
                    FunctionAppFilters.ByTenantAndId(request.TenantId, dependency.Dependent.ResourceId))
                .FirstOrDefaultAsync(cancellationToken);
            if (root is null)
                return new DeclarationPreconditionsChanged();
            var state = await ReadLifecycleStateAsync(root, session, cancellationToken);
            var fenced = await resources.UpdateOneAsync(
                session,
                FunctionAppFilters.AtPlanningVersion(root),
                Builders<FunctionApp>.Update.Inc(item => item.PlanningFence, 1),
                cancellationToken: cancellationToken);
            if (fenced.ModifiedCount != 1)
                return new DeclarationPreconditionsChanged();
            if (state.Placements.Count > 0 && await fencePlacements(
                    new ResourceDeploymentPlanningSnapshot(root.TenantId, ResourceType, root.Id, state.Placements),
                    session,
                    cancellationToken) is not ResourceDeploymentPlanningFenced)
                return new DeclarationPreconditionsChanged();

            if (state.Route is { } route)
            {
                var routeFenced = await routes.UpdateOneAsync(
                    session,
                    FunctionRouteBindingFilters.AtPlanningVersion(route),
                    Builders<FunctionRouteBinding>.Update.Inc(item => item.PlanningFence, 1),
                    cancellationToken: cancellationToken);
                if (routeFenced.ModifiedCount != 1)
                    return new DeclarationPreconditionsChanged();
            }

            foreach (var revision in state.Configuration)
            {
                var changed = await revisions.UpdateOneAsync(
                    session,
                    FunctionRevisionFilters.AtPlanningVersion(revision),
                    Builders<FunctionRevision>.Update.Inc(item => item.PlanningFence, 1),
                    cancellationToken: cancellationToken);
                if (changed.ModifiedCount != 1)
                    return new DeclarationPreconditionsChanged();
            }
        }

        return new DeclarationFenced();
    }
}

internal sealed record FunctionLifecycleState(
    FunctionApp Root,
    FunctionRouteBinding? Route,
    IReadOnlyList<FunctionRevision> Configuration,
    IReadOnlyList<ResourceDeploymentPlanningItem> Placements
);
