// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Domains.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using static Pole.Features.WebServices.Application.Declarations.WebServiceDeclarations;
using static Pole.Features.WebServices.Application.Declarations.WebServicePlanning;

namespace Pole.Features.WebServices.Application.Declarations;

internal sealed class WebServiceDeclarationLifecycle(
    IMongoCollection<WebService> services,
    LoadResourceDeploymentPlanningSnapshot loadPlanningPlacements,
    LoadSourceBuildConfigurationReference loadBuildConfiguration,
    IGitLifecyclePlanGuard lifecycleGuard,
    LoadResourceConnectionCascadePlanning loadCascadePlanning,
    IMediator mediator
)
{
    public async Task<ReadLifecycleResourceOutcome> ReadLifecycleAsync(
        ReadLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var current = await services
            .Find(session, WebServiceFilters.ById(request.TenantId, request.Resource.ResourceId))
            .FirstOrDefaultAsync(cancellationToken);
        if (current is null)
            return new GitLifecycleResourceAbsent();

        if (request.Resource.Address.Kind != Kind || current.Name != request.Resource.Address.Name)
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());

        var loaded = await loadPlanningPlacements(
            new ResourceDeploymentPlanningRequest(request.TenantId, ResourceType, current.Id),
            session,
            cancellationToken);
        var placements = loaded is ResourceDeploymentPlanningSnapshot found ? found.Items : [];
        return new GitLifecycleResourceSnapshot(
            request.Resource,
            new DeclarationVersionToken(LifecycleVersions(current, placements)),
            current.Lifecycle is DeletingWebServiceLifecycle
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
        var current = await services.Find(session, WebServiceFilters.ById(tenant, request.Resource.ResourceId))
            .FirstOrDefaultAsync(cancellationToken);
        if (current is null)
            return new GitLifecycleResourceRemoved();
        if (current.Name != request.Resource.Address.Name || request.Resource.Address.Kind != Kind)
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());

        var loaded = await loadPlanningPlacements(
            new ResourceDeploymentPlanningRequest(tenant, ResourceType, current.Id),
            session,
            cancellationToken);
        var placements = loaded is ResourceDeploymentPlanningSnapshot found ? found.Items : [];
        if (!SameLifecycleVersions(LifecycleVersions(current, placements), request.Expected.Documents))
            return new DeclarationPreconditionsChanged();

        var scope = await lifecycleGuard.ReadScopeAsync(request.Authority, session, cancellationToken);
        if (scope is StaleGitExecution stale)
            return stale;
        var approved = ((GitLifecycleApprovedScope)scope.Value).Resources;
        // What it used may be gone already, so a removal that has begun is not reviewed again.
        var deleting = current.Lifecycle is DeletingWebServiceLifecycle;
        if (!deleting && current.Spec.Image.SourceBuildConfigurationId is { } configurationId)
        {
            var configuration = approved.SingleOrDefault(item =>
                item.Resource.Address.Kind == "SourceBuildConfiguration" &&
                item.Resource.ResourceId == configurationId &&
                item.Action is GitLifecycleAction.Remove or GitLifecycleAction.Replace);
            if (configuration is null)
                return new DeclarationReadBlocked(new GitLifecycleDependencyRetained());

            var actual = await loadBuildConfiguration(
                new SourceBuildConfigurationReferenceRequest(tenant, configurationId),
                session,
                cancellationToken);
            if ((actual is SourceBuildConfigurationSnapshot existing && (configuration.Expected is null ||
                    !configuration.Expected.Documents.Any(item =>
                        item.DocumentId == SourceBuildConfigurationVersionKeys.Revision(configurationId) &&
                        item.Revision == existing.Revision))) || (actual is not SourceBuildConfigurationSnapshot &&
                    configuration.Expected is not null))
                return new DeclarationPreconditionsChanged();
        }

        var connections = deleting
            ? []
            : await loadCascadePlanning(
                new LoadResourceConnectionCascadePlanningRequest(tenant, ResourceType, current.Id),
                session,
                cancellationToken);
        foreach (var connection in connections)
        {
            var item = approved.SingleOrDefault(item => item.Resource.Address.Kind == "ResourceConnection" &&
                item.Resource.ResourceId == connection.ConnectionId &&
                item.Action is GitLifecycleAction.Remove or GitLifecycleAction.Replace);
            if (item?.Expected is null)
                return new DeclarationReadBlocked(new GitLifecycleDependencyRetained());
            if (ResourceConnectionPlanningVersion.FromDocuments(
                    connection.ConnectionId,
                    item.Expected.Documents.ToDictionary(item => item.DocumentId, item => item.Revision)) != connection)
                return new DeclarationPreconditionsChanged();
        }

        return await mediator.Send(
                new DeleteWebService(
                    tenant,
                    request.Resource.Address.Name,
                    Accepted: new AcceptedWebServiceRemoval(current.Id, connections)),
                cancellationToken) switch
            {
                WebServiceCommandOutcome outcome => outcome switch
                {
                    WebServiceSaved => new GitLifecycleRemovalRequested(),
                    WebServiceCommandError error => Refused(error),
                },
                // The removal's actor covers exactly this command, so the pipeline has no reason to refuse it.
                PipelineRejected => PlanningBlocked(WebServiceDeclarationError.UnexpectedOperation),
            };
    }

    private static RemoveLifecycleResourceOutcome Refused(WebServiceCommandError error) => error switch
    {
        ActorDeclined or WebServiceUpdateConflict { Reason: WebServiceUpdateConflictReason.GitOwnedConfiguration } =>
            new StaleGitExecution(),
        WebServiceHostnameAttachmentRemovalRequired or WebServiceUpdateConflict
        {
            Reason: WebServiceUpdateConflictReason.SecretBindingsRequireRemoval
        } => new DeclarationReadBlocked(new GitLifecycleDependencyRetained()),
        SourceBuildWebServiceHasActiveJobs => new DeclarationReadBlocked(new WebServiceLifecycleBuildInProgress()),
        WebServiceHasNoActiveDeployments => PlanningBlocked(WebServiceDeclarationError.PlacementUnavailable),
        ResourceDeploymentMutationError rejected => new DeclarationReadBlocked(
            new WebServiceLifecycleDeploymentRejected(rejected)),
        WebServiceNameNotFound or WebServiceVersionChanged or WebServiceChangedMeanwhile or WebServiceUpdateConflict
            or WebServiceConnectionsNotConfirmed => new DeclarationPreconditionsChanged(),
        // Only a creation or a change has these answers.
        WebServiceNameAlreadyExists or WebServiceReferenceUnavailable or ResourceGroupOwnershipError
            or WebServiceIsDeleting or WebServiceUpdateUnavailable or WebServiceImageMismatched
            or WebServiceConnectionNameRequired or WebServiceKeptConnectionConflict or WebServiceConnectionConflict
            or WebServiceDependencyUnavailable or DeploymentTargetNewWorkloadAdmissionError
            or DeploymentTargetPublicIngressAdmissionError or ComputeProfileResolutionError or GeneratedDomainZoneError
            or GeneratedHostnameBindingError or ResourceRegistrationMutationError or CreateResourceDeploymentError
            or AdvanceResourceDeploymentRevisionError or QuotaExecutionError => PlanningBlocked(
                WebServiceDeclarationError.UnexpectedOperation),
    };

    public async Task<IReadOnlyList<GitLifecycleDependency>> ReadDependenciesAsync(
        ReadLifecycleDependenciesRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var result = new List<GitLifecycleDependency>();
        using var cursor = await services.Find(session, WebServiceFilters.VisibleToTenant(request.TenantId))
            .ToCursorAsync(cancellationToken);
        while (await cursor.MoveNextAsync(cancellationToken))
            foreach (var current in cursor.Current)
                if (References(current, request.Resource))
                    result.Add(
                        new GitLifecycleDependency(
                            new GitLifecycleResourceReference(new ResourceAddress(Kind, current.Name), current.Id),
                            request.Resource,
                            new DeclarationVersionToken(LifecycleVersions(current, [])),
                            request.Resource.Address.Kind switch
                            {
                                "SourceBuildConfiguration" => GitLifecycleDependencyOrder
                                    .AfterDependentRemovalRequested,
                                "ResourceConnection" => GitLifecycleDependencyOrder.AfterRemovalRequested,
                                _ => GitLifecycleDependencyOrder.BeforeRemoval,
                            }));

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
                expected.Dependent == item.Dependent && expected.Target == item.Target &&
                expected.Order == item.Order &&
                SameLifecycleVersions(expected.Version.Documents, item.Version.Documents))))
            return new DeclarationPreconditionsChanged();

        foreach (var dependency in current)
        {
            var root = await services
                .Find(session, WebServiceFilters.ById(request.TenantId, dependency.Dependent.ResourceId))
                .FirstOrDefaultAsync(cancellationToken);
            if (root is null)
                return new DeclarationPreconditionsChanged();
            var fenced = await services.UpdateOneAsync(
                session,
                WebServiceFilters.AtPlanningVersion(root),
                Builders<WebService>.Update.Inc(item => item.PlanningFence, 1),
                cancellationToken: cancellationToken);
            if (fenced.ModifiedCount != 1)
                return new DeclarationPreconditionsChanged();
        }

        return new DeclarationFenced();
    }

    private static bool References(WebService current, GitLifecycleResourceReference target) =>
        target.Address.Kind switch
        {
            "ResourceGroup" => current.ResourceGroupId == target.ResourceId,
            "IsolationScope" => current.IsolationScopeId == target.ResourceId,
            "Secret" => current.Spec.Config.SecretEnvironmentReferences.Values.Any(item =>
                item.SecretId == target.ResourceId),
            "ResourceConnection" => current.Spec.Config.ConnectionEnvironmentReferences.Values.Any(item =>
                item.ConnectionId == target.ResourceId),
            "SourceBuildConfiguration" => current.Lifecycle is not DeletingWebServiceLifecycle &&
                current.Spec.Image.SourceBuildConfigurationId == target.ResourceId,
            _ => false,
        };
}
