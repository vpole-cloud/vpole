// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitOps.Contracts;
using Pole.Features.RedisServices.Application.Auditing;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Lifecycle;
using Pole.Features.RedisServices.Application.Mongo;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Mediator;

namespace Pole.Features.RedisServices.Application.Commands;

/// <summary>
///     Ends the time in which a deleted service can be restored, so the retention job erases it now. It does not wait for
///     the stop of the service. Only a user sends the command. A repeated one changes nothing.
/// </summary>
[RequiresTenantPermission(RedisServicesPermissions.Delete)]
public sealed record EraseRedis(
    string TenantId,
    string Name,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null
) : IMediatorRequest<RedisCommandOutcome>, ITenantResourceByNameOperation<Redis>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

internal sealed class EraseRedisHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    IMongoCollection<Redis> redisServices,
    LoadRedisByName loadRedis,
    ReloadRedis reloadRedis,
    LoadResourceDeployment loadPlacement,
    RecordResourceRetention recordRetention,
    StoreOutboxWrites storeOutboxWrites,
    IGitLifecycleCleanupProofRecorder cleanupProofs,
    RedisCommandTransaction transaction,
    TimeProvider clock
) : IMediatorOutcomeHandler<EraseRedis, RedisCommandOutcome>
{
    public async Task<RedisCommandOutcome> HandleAsync(EraseRedis command, CancellationToken cancellationToken)
    {
        var expectedId = authorizedNames.IdOf(command, actors.Current);
        var redis = await loadRedis(command.TenantId, command.Name, cancellationToken);
        if (redis is null || redis.Id != expectedId)
            return new RedisCommandError(new RedisNameNotFound(command.Name));
        if (command.ExpectedVersions?.Contains(new ResourceVersion(redis.Id, redis.Revision)) == false)
            return new RedisCommandError(new RedisRevisionChanged(redis.Id));

        return await transaction.RunAsync(
            redis,
            async (session, token) =>
            {
                if (await reloadRedis(redis, session, token) is not { } current)
                    return Changed();
                if (await loadPlacement(
                        new LoadResourceDeploymentRequest(
                            current.TenantId,
                            RedisResourceDeployment.ResourceType,
                            current.Id),
                        cancellationToken: token) is not { } placement)
                    return new RedisCommandError(
                        new ResourceDeploymentMutationError(new ResourceDeploymentPlacementUnavailable(current.Id)));

                var now = clock.GetUtcNow().UtcDateTime;
                if (current.Lifecycle.IsBeingErased(now))
                    return new PlacedRedis(current, placement, Changed: false);
                if (!current.Lifecycle.IsRestorable(now))
                    return new RedisCommandError(new RedisEraseUnavailable(current.Id));

                // Git may still own the service that it removed. An erasure changes nothing that Git declares, and the
                // run that removed the service waits for exactly this end.
                var erased = current.EraseNow(now);
                if ((await redisServices.ReplaceOneAsync(
                        session,
                        RedisFilters.AtPlanningVersion(current),
                        erased,
                        cancellationToken: token)).ModifiedCount != 1)
                    return Changed();
                await cleanupProofs.RecordDeletionStepAsync(current, erased, session, token);
                await recordRetention(
                    new RecordResourceRetentionRequest(
                        erased.TenantId,
                        RedisResourceDeployment.ResourceType,
                        erased.Id,
                        ((DeletingRedisLifecycle)erased.Lifecycle).DeletionDeadlineUtc),
                    session,
                    token);
                await storeOutboxWrites(session, [OutboxWrite.Create(current.ToUpdateEvent(erased))], token);
                return new PlacedRedis(erased, placement, RedisAudit.Entry(erased, RedisAudit.ErasureRequested));
            },
            cancellationToken);

        RedisStepOutcome Changed() => command.ExpectedVersions is null
            ? new RedisCommandError(new RedisUpdateConflict(redis.Id))
            : new RedisCommandError(new RedisRevisionChanged(redis.Id));
    }
}
