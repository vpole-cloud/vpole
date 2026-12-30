// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Quotas.Contracts;
using Pole.Features.RedisServices.Application.Auditing;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Mediator;

namespace Pole.Features.RedisServices.Application.Commands;

/// <summary>
///     Starts a deleted service again with its data, until its deletion deadline. It needs the quota of a running service
///     again; without it the service stays deleted and can be restored later. A repository cannot ask for a restore, so
///     only a user sends the command.
/// </summary>
[RequiresTenantPermission(RedisServicesPermissions.Write)]
public sealed record RestoreRedis(
    string TenantId,
    string Name,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null
) : IMediatorRequest<RedisCommandOutcome>, ITenantResourceByNameOperation<Redis>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

internal sealed class RestoreRedisHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadRedisByName loadRedis,
    ReloadRedis reloadRedis,
    LoadSinglePlacement loadSinglePlacement,
    RedisProvisioning provisioning,
    RestoreConnectionsForResource restoreConnections,
    RedisCommandTransaction transaction,
    TimeProvider clock
) : IMediatorOutcomeHandler<RestoreRedis, RedisCommandOutcome>
{
    /// <summary>The reconciler moves a placement too, so only that conflict is repeated, with every check.</summary>
    public Task<RedisCommandOutcome> HandleAsync(RestoreRedis command, CancellationToken cancellationToken) =>
        ResourceDeploymentRevisionRetry.RunAsync(
            ct => AttemptAsync(command, ct),
            outcome => outcome.Value is RedisCommandError
            {
                Value: ResourceDeploymentMutationError { Value: ResourceDeploymentChanged },
            },
            cancellationToken);

    private async Task<RedisCommandOutcome> AttemptAsync(RestoreRedis command, CancellationToken cancellationToken)
    {
        var expectedId = authorizedNames.IdOf(command, actors.Current);
        var redis = await loadRedis(command.TenantId, command.Name, cancellationToken);
        if (redis is null || redis.Id != expectedId)
            return new RedisCommandError(new RedisNameNotFound(command.Name));
        if (command.ExpectedVersions?.Contains(new ResourceVersion(redis.Id, redis.Revision)) == false)
            return new RedisCommandError(new RedisRevisionChanged(redis.Id));
        if (!redis.Lifecycle.IsRestorable(clock.GetUtcNow().UtcDateTime))
            return new RedisCommandError(new RedisRestoreUnavailable(redis.Id));

        if (await loadSinglePlacement(
                new ResourceDeploymentPlanningRequest(redis.TenantId, RedisResourceDeployment.ResourceType, redis.Id),
                cancellationToken) is not { } placement)
            return new RedisCommandError(
                new ResourceDeploymentMutationError(new ResourceDeploymentPlacementUnavailable(redis.Id)));

        var running = RedisQuotaInput.Create(
            placement.Compute.Requests.CpuMillis,
            placement.Compute.Requests.MemoryMi,
            redis.Spec.Storage.SizeGb);
        return await transaction.RunAsync(
            new RedisUsageChange(
                redis,
                new UpdateQuotaMutation<RedisQuotaInput>(RedisQuotaInput.Stopped(redis.Spec.Storage.SizeGb), running)),
            async (session, token) =>
            {
                if (await reloadRedis(redis, session, token) is not { } current)
                    return command.ExpectedVersions is null
                        ? new RedisCommandError(new RedisUpdateConflict(redis.Id))
                        : new RedisCommandError(new RedisRevisionChanged(redis.Id));

                // The deadline can pass while the transaction waits or is repeated.
                var now = clock.GetUtcNow().UtcDateTime;
                if (!current.Lifecycle.IsRestorable(now))
                    return new RedisCommandError(new RedisRestoreUnavailable(current.Id));

                return await provisioning.RestoreAsync(
                        current,
                        RedisApplyTarget.Of(placement),
                        now,
                        session,
                        token) switch
                    {
                        PlacedRedis restored => await RestoreConnectionsAsync(restored, session, token),
                        RedisCommandError error => error,
                    };
            },
            cancellationToken);
    }

    /// <summary>The service is stored as active before this, so its connections find its endpoint.</summary>
    private async Task<RedisStepOutcome> RestoreConnectionsAsync(
        PlacedRedis restored,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var redis = restored.Redis;
        return await restoreConnections(
                new RestoreConnectionsForResourceRequest(
                    redis.TenantId,
                    RedisResourceDeployment.ResourceType,
                    redis.Id),
                session,
                cancellationToken) switch
            {
                LostResourceConnections lost => restored with
                {
                    AuditEntry = RedisAudit.Entry(redis, RedisAudit.Restored),
                    LostConnections = lost,
                },
                ResourceConnectionCascadeConflict => new RedisCommandError(new RedisUpdateConflict(redis.Id)),
            };
    }
}
