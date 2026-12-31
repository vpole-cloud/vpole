// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitOps.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Mongo;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.RedisServices.Application.Lifecycle;

internal sealed record RedisPurgeStarted;

internal sealed record RedisPurgeConflict;

internal union BeginRedisPurgeOutcome(RedisPurgeStarted, RedisPurgeConflict);

/// <summary>
///     Starts the erasure of every deleted service whose deadline has passed: its placement is removed with its volume.
///     <see cref="FinalizeRedisServiceDeletionConsumer" /> finishes when the cluster has confirmed the removal.
/// </summary>
public sealed class RedisRetentionJob(
    IMongoCollection<Redis> redisServices,
    MongoRunTransaction transactions,
    LoadResourceDeployment loadPlacement,
    RequestExactResourceDeploymentDeletion deletePlacement,
    CascadeConnectionsForResourceDeletion cascadeConnections,
    StoreOutboxWrites storeOutboxWrites,
    IGitLifecycleCleanupProofRecorder cleanupProofs,
    TimeProvider clock,
    ILogger<RedisRetentionJob> logger
)
{
    private const int PageSize = 100;

    public async Task ProcessAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        string? after = null;
        // Background discovery intentionally spans tenants; each mutation uses the persisted tenant.
        while (true)
        {
            var page = await redisServices.Find(RedisFilters.PurgeDue(now, after))
                .SortBy(redis => redis.Id)
                .Limit(PageSize)
                .ToListAsync(cancellationToken);
            foreach (var redis in page)
                await IsolatedAsync(redis, cancellationToken);
            if (page.Count < PageSize)
                return;
            after = page[^1].Id;
        }
    }

    /// <summary>One service that cannot be erased must not stop the others. The next run tries it again.</summary>
    private async Task IsolatedAsync(Redis redis, CancellationToken cancellationToken)
    {
        try
        {
            if (await BeginPurgeAsync(redis, cancellationToken) is RedisPurgeConflict)
                logger.LogInformation(
                    "Redis {RedisId} of tenant {TenantId} changed while its erasure started; the next run tries again",
                    redis.Id,
                    redis.TenantId);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(
                exception,
                "The erasure of Redis {RedisId} of tenant {TenantId} could not start",
                redis.Id,
                redis.TenantId);
        }
    }

    private Task<BeginRedisPurgeOutcome> BeginPurgeAsync(Redis redis, CancellationToken cancellationToken) =>
        transactions.InvokeOutcomeAsync<BeginRedisPurgeOutcome>(
            async (transaction, token) =>
            {
                var purging = redis.BeginPurge(clock.GetUtcNow().UtcDateTime);
                if ((await redisServices.ReplaceOneAsync(
                        transaction.Session,
                        RedisFilters.AtPlanningVersion(redis),
                        purging,
                        cancellationToken: token)).ModifiedCount != 1)
                    return transaction.Abort(new RedisPurgeConflict());

                // The service cannot be restored any more, so its suspended connections release their names. This comes before
                // the removal of the placement, which an active connection would refuse.
                if (await cascadeConnections(
                        new CascadeConnectionsForResourceDeletionRequest(
                            redis.TenantId,
                            RedisResourceDeployment.ResourceType,
                            redis.Id),
                        transaction.Session,
                        token) is ResourceConnectionCascadeConflict)
                    return transaction.Abort(new RedisPurgeConflict());

                if (await loadPlacement(
                        new LoadResourceDeploymentRequest(
                            redis.TenantId,
                            RedisResourceDeployment.ResourceType,
                            redis.Id),
                        cancellationToken: token) is not { } placement)
                    return transaction.Abort(new RedisPurgeConflict());

                // The removal gets a newer generation than every stop and apply, so it runs after them.
                if (await deletePlacement(
                        new ResourceDeploymentExactMutationRequest(
                            redis.TenantId,
                            RedisResourceDeployment.ResourceType,
                            redis.Id,
                            placement.DeploymentId,
                            placement.DeploymentRevision,
                            placement.Compute.Profile,
                            ResourceRevision: purging.Revision),
                        transaction.Session,
                        token) is ResourceDeploymentMutationError)
                    return transaction.Abort(new RedisPurgeConflict());

                await cleanupProofs.RecordDeletionStepAsync(redis, purging, transaction.Session, token);
                await storeOutboxWrites(transaction.Session, [OutboxWrite.Create(redis.ToUpdateEvent(purging))], token);
                return transaction.Commit(new RedisPurgeStarted());
            },
            cancellationToken);
}
