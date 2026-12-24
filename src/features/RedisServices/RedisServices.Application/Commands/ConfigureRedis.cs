// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Actors;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Quotas.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Declarations;
using Pole.Features.RedisServices.Application.Endpoints;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Mediator;

namespace Pole.Features.RedisServices.Application.Commands;

/// <summary>The IDs that Git accepted for a declared service and its compute profile.</summary>
public sealed record AcceptedRedisConfiguration(
    string RedisId,
    string ComputeProfileId
);

/// <summary>
///     Changes what may change after creation and activates a prepared service. Without a compute profile the placement
///     keeps its current one.
/// </summary>
[RequiresTenantPermission(RedisServicesPermissions.Write)]
public sealed record ConfigureRedis(
    string TenantId,
    string Name,
    ImmutableHashSet<string> Tags,
    string? ComputeProfile = null,
    AcceptedRedisConfiguration? Accepted = null
) : IMediatorRequest<RedisCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<Redis>
{
    string ITenantResourceCommand.ResourceKind => DeclarativeRedisProvider.ResourceKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceByNameOperation.ResourceName => Name;
}

internal sealed class ConfigureRedisHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadRedisByName loadRedis,
    ReloadRedis reloadRedis,
    LoadResourceDeploymentPlanningSnapshot loadPlacements,
    CommandTransactions transactions,
    RedisReferenceResolver references,
    RedisProvisioning provisioning,
    RedisCommandTransaction transaction
) : IMediatorOutcomeHandler<ConfigureRedis, RedisCommandOutcome>
{
    public async Task<RedisCommandOutcome> HandleAsync(ConfigureRedis command, CancellationToken cancellationToken)
    {
        var expectedId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted?.RedisId ??
            throw new InvalidOperationException("An automation actor configures only a service that it accepted.");
        var redis = await loadRedis(command.TenantId, command.Name, cancellationToken);
        if (redis is null || redis.Id != expectedId)
            return new RedisCommandError(new RedisNameNotFound(command.Name));
        if (redis.Lifecycle is DeletingRedisLifecycle)
            return new RedisCommandError(new RedisUpdateUnavailable(redis.Id));

        if (await LoadPlacementAsync(redis, cancellationToken) is not { } placement)
            return new RedisCommandError(
                new ResourceDeploymentMutationError(new ResourceDeploymentPlacementUnavailable(redis.Id)));

        var selection = await references.SelectComputeAsync(
            new RedisComputeSelection(
                redis.TenantId,
                command.ComputeProfile,
                command.Accepted?.ComputeProfileId,
                placement),
            cancellationToken);
        if (selection is RedisCommandError unavailable)
            return unavailable;
        var compute = (ResourceDeploymentComputeConfiguration)selection.Value;

        return await transaction.RunAsync(
            new RedisUsageChange(
                redis,
                new UpdateQuotaMutation<RedisQuotaInput>(
                    RedisQuotaInput.Create(placement.Compute.Requests.CpuMillis, placement.Compute.Requests.MemoryMi),
                    RedisQuotaInput.Create(compute.Requests.CpuMillis, compute.Requests.MemoryMi))),
            async (session, token) =>
            {
                if (await reloadRedis(redis, session, token) is not { } current)
                    return new RedisCommandError(new RedisUpdateConflict(redis.Id));

                var activated = await provisioning.ActivateAsync(
                    new RedisActivation(
                        current,
                        command.Tags,
                        placement.DeploymentId,
                        placement.Revision,
                        placement.Compute.ComputeProfileId,
                        compute),
                    session,
                    token);
                if (activated is not PlacedRedis active)
                    return activated;

                var changes = RedisAudit.UpdateChanges(
                    current,
                    active.Redis,
                    (placement.Compute.ComputeProfileId, placement.Compute.DisplayName),
                    (compute.ComputeProfileId, compute.DisplayName));
                return changes.Count == 0
                    ? active
                    : active with { AuditEntry = RedisAudit.Entry(active.Redis, RedisAudit.Updated, changes) };
            },
            cancellationToken);
    }

    private async Task<ResourceDeploymentPlanningItem?> LoadPlacementAsync(
        Redis redis,
        CancellationToken cancellationToken) => await transactions.InvokeOutcomeAsync<LoadedPlacement>(
        async (tx, token) => tx.Commit(
            new LoadedPlacement(
                await loadPlacements(
                    new ResourceDeploymentPlanningRequest(
                        redis.TenantId,
                        RedisResourceDeployment.ResourceType,
                        redis.Id),
                    tx.Session,
                    token) is ResourceDeploymentPlanningSnapshot { Items: [var item] } &&
                item.State != ResourceDeploymentPlanningState.Deleting
                    ? item
                    : null)),
        cancellationToken) is { Item: { } placement }
        ? placement
        : null;

    private sealed record LoadedPlacement(
        ResourceDeploymentPlanningItem? Item
    );
}
