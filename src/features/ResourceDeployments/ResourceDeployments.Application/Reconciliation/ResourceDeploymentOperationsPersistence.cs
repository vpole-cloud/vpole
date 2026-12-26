// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Application.Mongo;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Reconciliation;

/// <summary>
///     Every deployment is counted once. <paramref name="Retrying" /> holds those whose last attempt failed and that Pole
///     repeats, also while the next attempt waits or runs, so <paramref name="Failed" /> holds only final failures.
/// </summary>
public sealed record ResourceDeploymentOperationCounts(
    long Waiting,
    long Accepted,
    long Running,
    long Applied,
    long Retrying,
    long Failed
);

public sealed record ResourceDeploymentOperationsPage(
    IReadOnlyList<ResourceDeploymentOperationDto> Items,
    long TotalCount,
    int PageNumber,
    int PageSize,
    ResourceDeploymentOperationCounts Counts,
    DateTime CheckedAtUtc
);

public sealed class ResourceDeploymentOperationsPersistence(
    IMongoCollection<ResourceDeployment> deployments,
    LoadRegisteredResource loadResource,
    LookupDeploymentTarget lookupTarget,
    TimeProvider clock
)
{
    public async Task<ResourceDeployment?> LoadAsync(
        string tenantId,
        string deploymentId,
        CancellationToken cancellationToken) => await deployments
        .Find(ResourceDeploymentFilters.ForTenantDeployment(tenantId, deploymentId))
        .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    ///     The deployments among these IDs in <paramref name="scope" />, in the order of the IDs. An ID that is not
    ///     visible is left out, and a repeated one counts once.
    /// </summary>
    public async Task<IReadOnlyList<ResourceDeployment>> LoadVisibleAsync(
        TenantReadScope scope,
        IReadOnlyCollection<string> deploymentIds,
        CancellationToken cancellationToken)
    {
        var ids = deploymentIds.Distinct(StringComparer.Ordinal).ToArray();
        var visible = await deployments.Find(ResourceDeploymentFilters.VisibleByIds(scope, ids))
            .ToListAsync(cancellationToken);
        var byId = visible.ToDictionary(deployment => deployment.Id, StringComparer.Ordinal);
        return ids.Where(byId.ContainsKey).Select(id => byId[id]).ToArray();
    }

    /// <summary>
    ///     A page of the operations in <paramref name="scope" />, the tenant and groups the caller may list. Items,
    ///     the total and the state counts share one base filter.
    /// </summary>
    public async Task<ResourceDeploymentOperationsPage> PageAsync(
        TenantReadScope scope,
        string? resourceType,
        string? resourceId,
        int page,
        int size,
        CancellationToken cancellationToken)
    {
        var tenantId = scope.TenantId;
        var filter = ResourceDeploymentFilters.ForOperations(scope, resourceType, resourceId);
        var count = await deployments.CountDocumentsAsync(filter, cancellationToken: cancellationToken);
        var rows = await deployments.Find(filter)
            .SortByDescending(deployment => deployment.UpdatedAtUtc)
            .ThenBy(deployment => deployment.Id)
            .Skip((page - 1) * size)
            .Limit(size)
            .ToListAsync(cancellationToken);
        var items = new List<ResourceDeploymentOperationDto>();
        var owners = new Dictionary<(string Type, string Id), RegisteredResource?>();
        var targets = new Dictionary<string, DeploymentTargetLookupDto?>();
        foreach (var deployment in rows)
        {
            var key = (deployment.ResourceType, deployment.ResourceId);
            if (!owners.TryGetValue(key, out var owner))
            {
                owner = await loadResource(
                    new LoadRegisteredResourceRequest(
                        TenantId: tenantId,
                        ResourceTypeId: ResourceTypeId.Create(deployment.ResourceType),
                        ResourceId: deployment.ResourceId),
                    cancellationToken: cancellationToken);
                owners[key] = owner;
            }

            var targetId = deployment.ResolvedPlacement.DeploymentTargetId;
            if (!targets.TryGetValue(targetId, out var target))
            {
                target = await lookupTarget(targetId, cancellationToken) switch
                {
                    DeploymentTargetLookupDto found => found,
                    DeploymentTargetLookupError => null,
                };
                targets[targetId] = target;
            }

            items.Add(
                ToOperation(
                        deployment,
                        owner?.TenantId == tenantId && owner.ResourceGroupId == deployment.ResourceGroupId
                            ? owner.DisplayName
                            : null,
                        ResourceDeploymentIsolationProjection.FromPolicy(
                            target?.NetworkPolicy ?? DeploymentTargetNetworkPolicyDto.Unknown)) with
                    {
                        OperationGeneration = deployment.State.Generation, TargetDisplayName = target?.DisplayName,
                    });
        }

        var counts = new ResourceDeploymentOperationCounts(
            await CountAsync<WaitingForRuntimeCellResourceDeploymentState>() +
            await CountAsync<PreparedResourceDeploymentState>(),
            await CountAsync<PendingResourceDeploymentState>(),
            await CountAsync<ReconcilingResourceDeploymentState>(),
            await CountAsync<AppliedResourceDeploymentState>(),
            await deployments.CountDocumentsAsync(
                ResourceDeploymentFilters.ForRetryingOperations(filter),
                cancellationToken: cancellationToken),
            await CountAsync<FailedResourceDeploymentState>());
        return new ResourceDeploymentOperationsPage(items, count, page, size, counts, clock.GetUtcNow().UtcDateTime);

        Task<long> CountAsync<TState>()
            where TState : ResourceDeploymentState => deployments.CountDocumentsAsync(
            ResourceDeploymentFilters.ForOperationState<TState>(filter),
            cancellationToken: cancellationToken);
    }

    public static ResourceDeploymentOperationDto ToOperation(
        ResourceDeployment deployment,
        string? name,
        ResourceDeploymentIsolationDto isolation) => deployment.State switch
    {
        PreparedResourceDeploymentState state => new ResourceDeploymentOperationDto(
            deployment.ToDto(isolation),
            name,
            "Prepared",
            0,
            deployment.CreatedAtUtc,
            false,
            null),
        WaitingForRuntimeCellResourceDeploymentState state => new ResourceDeploymentOperationDto(
            deployment.ToDto(isolation),
            name,
            "Waiting",
            0,
            state.RequestedAtUtc,
            false,
            null),
        PendingResourceDeploymentState state => new ResourceDeploymentOperationDto(
            deployment.ToDto(isolation),
            name,
            "Accepted",
            state.AttemptCount,
            state.RequestedAtUtc,
            false,
            null),
        ReconcilingResourceDeploymentState state => new ResourceDeploymentOperationDto(
            deployment.ToDto(isolation),
            name,
            "Running",
            state.AttemptCount,
            state.StartedAtUtc,
            false,
            null),
        AppliedResourceDeploymentState state => new ResourceDeploymentOperationDto(
            deployment.ToDto(isolation),
            name,
            "Applied",
            0,
            state.AppliedAtUtc,
            false,
            null),
        FailedResourceDeploymentState state => new ResourceDeploymentOperationDto(
            deployment.ToDto(isolation),
            name,
            "Failed",
            state.AttemptCount,
            state.FailedAtUtc,
            state.Retryable,
            state.Retryable ? state.RetryNotBeforeUtc : null),
        DeletedResourceDeploymentState state => new ResourceDeploymentOperationDto(
            deployment.ToDto(isolation),
            name,
            "Deleted",
            0,
            state.DeletedAtUtc,
            false,
            null),
        _ => throw new InvalidOperationException("Unrecognized resource deployment state."),
    };
}
