// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Admission;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Application.Reconciliation;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.StorageProfiles.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Creation;

internal sealed class MongoCreateResourceDeploymentSet(
    IMongoCollection<ResourceDeployment> resourceDeployments,
    StoreOutboxWrites storeOutboxWrites,
    ResolveResourceGroupPlacements resolveResourceGroupPlacements,
    FenceDeploymentTargetWorkloadConfigurations fenceDeploymentTargetWorkloadConfigurations,
    FenceResolvedComputeProfiles fenceResolvedComputeProfiles,
    FenceStorageProfileResolution fenceStorageProfileResolution,
    ResourceDeploymentConnectionGuard connectionGuard,
    TimeProvider timeProvider,
    ResourceDeploymentIsolationProjection isolation,
    ResourceDeploymentAdapterCatalog adapters
)
{
    public Task<CreateResourceDeploymentSetOutcome> InvokeAsync(
        CreateResourceDeploymentSetRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default) => PersistSetAsync(
        request,
        session,
        cancellationToken,
        retainsPlacement: false);

    /// <summary>
    ///     A set that retains its placement copies target and compute from a workload that already runs. It selects no
    ///     compute profile, and the caller has fenced the target.
    /// </summary>
    internal async Task<CreateResourceDeploymentSetOutcome> PersistSetAsync(
        CreateResourceDeploymentSetRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken,
        bool retainsPlacement)
    {
        ResourceDeploymentPersistenceGuards.EnsureActiveTransaction(session, "Resource deployment creation");
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Deployments);
        if (request.Deployments.Any(static deployment => deployment is null))
            throw new ArgumentException("A deployment set cannot contain null entries.", nameof(request));
        if (request.Deployments.Count == 0)
            throw new ArgumentException("At least one resource deployment is required.", nameof(request));

        var duplicateDeployment = request.Deployments
            .GroupBy(item => item.DeploymentId, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateDeployment is not null)
            throw new ArgumentException("Resource deployment IDs must be unique.", nameof(request));
        var first = request.Deployments[0];
        if (request.Deployments.Any(item => !string.Equals(item.TenantId, first.TenantId, StringComparison.Ordinal) ||
                !string.Equals(item.ResourceType.Value, first.ResourceType.Value, StringComparison.Ordinal) ||
                !string.Equals(item.ResourceId, first.ResourceId, StringComparison.Ordinal) ||
                !string.Equals(item.ResourceGroupId, first.ResourceGroupId, StringComparison.Ordinal) ||
                !string.Equals(item.IsolationScopeId, first.IsolationScopeId, StringComparison.Ordinal) ||
                item.ResourceRevision != first.ResourceRevision ||
                item.PlacementCapability != first.PlacementCapability))
            throw new ArgumentException(
                "A deployment set must belong to one tenant, resource, resource revision, resource group, isolation scope, and placement capability.",
                nameof(request));
        // The capability is part of the placement key: another one would let a resource with one placement get a second.
        if (first.PlacementCapability != adapters.GetRequired(first.ResourceType.Value).PlacementCapability)
            throw new ArgumentException(
                $"Resource type '{first.ResourceType.Value}' is not registered with placement capability '{first.PlacementCapability}'.",
                nameof(request));
        if (request.Deployments.Any(item => !string.Equals(
                item.Compute.DeploymentTargetId,
                item.Target.DeploymentTargetId,
                StringComparison.Ordinal)) ||
            request.Deployments
                .Select(item => item.Target.DeploymentTargetId)
                .Distinct(StringComparer.Ordinal)
                .Count() != request.Deployments.Count)
            throw new ArgumentException(
                "Each deployment must have one unique target matching its compute snapshot.",
                nameof(request));

        if (request.Deployments.Any(item => item.Storage is not null && item.StorageSizeGb is null))
            throw new ArgumentException("A placement with storage must state its volume size.", nameof(request));

        if (!await connectionGuard.FenceAsync(
                first.TenantId,
                first.ResourceType,
                first.ResourceId,
                session,
                cancellationToken))
            return new CreateResourceDeploymentError(new ResourcePlacementUnavailable(first.ResourceGroupId));

        if (!retainsPlacement)
        {
            var targetFenceRequests = request.Deployments
                .Select(item => new DeploymentTargetWorkloadConfigurationFenceRequest(
                    item.Target.DeploymentTargetId,
                    item.Target.WorkloadConfigurationRevision))
                .Distinct()
                .ToArray();
            var targetFence = await fenceDeploymentTargetWorkloadConfigurations(
                targetFenceRequests,
                session,
                cancellationToken);
            if (targetFence is DeploymentTargetWorkloadConfigurationFenceRejected)
                return new CreateResourceDeploymentError(
                    new ResourceDeploymentTargetConfigurationChanged(
                        targetFenceRequests.Select(request => request.DeploymentTargetId).ToArray()));
        }

        var compute = request.Deployments.Select(item => item.Compute.ToDomain()).ToArray();
        if (!retainsPlacement)
        {
            var computeFenceRequests = request.Deployments
                .Select(item => new ComputeProfileResolutionFenceRequest(
                    item.Compute.ComputeProfileId,
                    item.Compute.DeploymentTargetId,
                    item.TenantId,
                    item.ResourceType))
                .ToArray();
            if (await fenceResolvedComputeProfiles(computeFenceRequests, session, cancellationToken) is not
                ComputeProfilesFenced fenced)
                return new CreateResourceDeploymentError(
                    new ResourceDeploymentComputeConfigurationChanged(
                        computeFenceRequests.Select(fence => fence.ComputeProfileId).ToArray()));

            compute = fenced.Profiles
                .Zip(request.Deployments, (profile, item) => profile.ToDomain().WithResourcesOf(item.Compute))
                .ToArray();
        }

        foreach (var storage in request.Deployments
                     .Where(item => item.Storage is not null)
                     .Select(item => new StorageProfileResolutionFenceRequest(
                         new StorageProfileResolutionRequest(
                             item.Storage!.StorageProfileId,
                             item.Target.DeploymentTargetId,
                             item.TenantId,
                             item.ResourceType,
                             item.StorageSizeGb!.Value),
                         item.Storage.StorageClassName))
                     .Distinct())
        {
            var storageFence = await fenceStorageProfileResolution(storage, session, cancellationToken);
            if (storageFence is StorageProfileResolutionFenceRejected rejected)
                return new CreateResourceDeploymentError(
                    new ResourceDeploymentStorageConfigurationChanged(rejected.StorageProfileId));
        }

        var placementResult = await resolveResourceGroupPlacements(
            new ResolveResourceGroupPlacementsRequest(
                TenantId: first.TenantId,
                ResourceGroupId: first.ResourceGroupId,
                IsolationScopeId: first.IsolationScopeId,
                DeploymentTargetIds: request.Deployments.Select(item => item.Target.DeploymentTargetId).ToArray()),
            session: session,
            cancellationToken: cancellationToken);
        return placementResult switch
        {
            ResourceGroupPlacementError placementFailure => MapPlacementFailure(
                first.ResourceGroupId,
                placementFailure),
            ResourcePlacements success => await PersistResolvedDeploymentsAsync(
                request,
                success.Items,
                compute,
                session,
                cancellationToken),
        };
    }

    private async Task<CreateResourceDeploymentSetOutcome> PersistResolvedDeploymentsAsync(
        CreateResourceDeploymentSetRequest request,
        IReadOnlyList<ResourcePlacement> placements,
        IReadOnlyList<ResolvedComputeConfiguration> compute,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (placements.Count != request.Deployments.Count)
            throw new InvalidOperationException("Resource placement returned an incomplete deployment set.");
        if (placements.Any(placement =>
                placement.State is ResourcePlacementState.Deleting or ResourcePlacementState.Deleted))
        {
            var deleting = placements.First(placement =>
                placement.State is ResourcePlacementState.Deleting or ResourcePlacementState.Deleted);
            return new CreateResourceDeploymentError(new ResourcePlacementDeleting(deleting.DeploymentTargetId));
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var deployments = request.Deployments
            .Select((item, index) =>
            {
                var placement = placements[index];
                if (!string.Equals(
                        placement.DeploymentTargetId,
                        item.Target.DeploymentTargetId,
                        StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        "Resource placement returned deployment targets in an unexpected order.");
                return ResourceDeploymentFactory.Create(
                    item.TenantId,
                    item.ResourceType,
                    item.ResourceId,
                    item.ResourceGroupId,
                    placement.IsolationScopeId,
                    ResolvedResourcePlacement.Create(
                        placement.RuntimeCellId,
                        placement.DeploymentTargetId,
                        placement.KubernetesNamespace,
                        placement.RuntimeCellGeneration,
                        item.Target.WorkloadConfigurationRevision,
                        item.Target.Ingress.ToDomain(),
                        item.Storage.ToDomain(),
                        compute[index],
                        now),
                    item.PlacementCapability,
                    runtimeCellReady: placement.State == ResourcePlacementState.Ready,
                    ResourceDeploymentFactory.DefaultOptions with
                    {
                        Id = item.DeploymentId,
                        CreatedAtUtc = now,
                        ResourceRevision = item.ResourceRevision,
                        FixedReplicas = item.FixedReplicas,
                        DeferredActivation = item.DeferredActivation,
                    });
            })
            .ToArray();
        await resourceDeployments.InsertManyAsync(session, deployments, cancellationToken: cancellationToken);
        var first = request.Deployments[0];
        var connectionConflict = await connectionGuard.ReconcileAsync(
            first.TenantId,
            first.ResourceType,
            first.ResourceId,
            session,
            cancellationToken);
        if (connectionConflict is not null)
            return new CreateResourceDeploymentError(connectionConflict);

        await storeOutboxWrites(
            session,
            deployments.Where(deployment => deployment.State is PendingResourceDeploymentState)
                .Select(deployment => deployment.ToCurrentRequestWrite())
                .ToArray(),
            cancellationToken);

        return new CreatedResourceDeployments(await isolation.ProjectAsync(deployments, cancellationToken));
    }

    private static CreateResourceDeploymentError MapPlacementFailure(
        string resourceGroupId,
        ResourceGroupPlacementError error) => error switch
    {
        ResourceGroupPlacementResourceGroupNotFound => new CreateResourceDeploymentError(
            new ResourcePlacementResourceGroupNotFound(resourceGroupId)),
        ResourceGroupPlacementResourceGroupDeleting or ResourceGroupPlacementIsolationScopeNotFound
            or ResourceGroupPlacementIsolationScopeDeleting or ResourceGroupPlacementDeploymentTargetRejected
            or ResourceGroupPlacementDeploymentTargetReferenceRejected or ResourceGroupPlacementTargetResolutionChanged
            or ResourceGroupPlacementChanged => new CreateResourceDeploymentError(
                new ResourcePlacementUnavailable(resourceGroupId)),
    };
}
