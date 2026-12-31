// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Outbox.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Declarations;
using Pole.Features.RedisServices.Application.Mongo;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;

namespace Pole.Features.RedisServices.Application.Lifecycle;

public sealed record RedisDeletionConflict(
    string RedisId
);

public sealed record RedisDeletionStarted;

public sealed record RedisSecretBindingRemovalRequired(
    string RedisId
);

public sealed record RedisDeletion(
    Redis Current,
    Redis Replacement,
    IReadOnlyList<ResourceConnectionPlanningVersion>? ReviewedConnections = null
);

public union BeginRedisDeletionOutcome(
    RedisDeletionStarted,
    RedisSecretBindingRemovalRequired,
    RedisDeletionConflict,
    RedisGitOwnedConfiguration);

public delegate Task<BeginRedisDeletionOutcome> BeginRedisDeletion(
    RedisDeletion request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

internal sealed class MongoBeginRedisDeletion(
    FenceRegisteredResource fenceRegisteredResource,
    CascadeConnectionsForResourceDeletion cascadeConnections,
    RecordResourceRetention recordRetention,
    IMongoCollection<Redis> redisServices,
    IGitOwnership git,
    EnsureConsumerSecretBindingRemoval ensureBindingsRemovable,
    StoreOutboxWrites storeOutboxWrites
)
{
    public async Task<BeginRedisDeletionOutcome> InvokeAsync(
        RedisDeletion request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        var current = request.Current;
        var replacement = request.Replacement;
        RedisPersistenceGuards.EnsureTransaction(session, "Redis deletion start");
        RedisPersistenceGuards.EnsureSameIdentity(current, replacement);
        if (!await git.AllowsRemovalAsync(
                new GitOwnedResourceRequest(current.TenantId, DeclarativeRedisProvider.ResourceKind, current.Id),
                session,
                cancellationToken))
            return new RedisGitOwnedConfiguration(current.Id);

        RedisPersistenceGuards.EnsureDeletionTransition(current, replacement);
        var bindings = await ensureBindingsRemovable(
            new EnsureConsumerSecretBindingRemovalRequest(
                current.TenantId,
                RedisResourceDeployment.ResourceType,
                current.Id),
            session,
            cancellationToken);
        if (bindings is ConsumerSecretBindingsRequireRemoval)
            return new RedisSecretBindingRemovalRequired(current.Id);
        if (bindings is ConsumerSecretBindingDeletionChanged)
            return new RedisDeletionConflict(current.Id);

        var keptUntil = ((DeletingRedisLifecycle)replacement.Lifecycle).DeletionDeadlineUtc;
        var registration = await fenceRegisteredResource(
            new FenceRegisteredResourceRequest(
                TenantId: current.TenantId,
                ResourceTypeId: RedisResourceDeployment.ResourceType,
                ResourceId: current.Id),
            session: session,
            cancellationToken: cancellationToken);
        if (registration is null)
            return new RedisDeletionConflict(current.Id);
        var cascade = await cascadeConnections(
            new CascadeConnectionsForResourceDeletionRequest(
                TenantId: current.TenantId,
                ResourceType: RedisResourceDeployment.ResourceType,
                ResourceId: current.Id,
                ReviewedConnections: request.ReviewedConnections,
                RestorableUntilUtc: keptUntil),
            session: session,
            cancellationToken: cancellationToken);
        var cascadeConflict = cascade switch
        {
            ResourceConnectionsCascaded => null,
            ResourceConnectionCascadeConflict => new RedisDeletionConflict(current.Id),
        };
        if (cascadeConflict is not null)
            return cascadeConflict;

        var replace = await redisServices.ReplaceOneAsync(
            session,
            RedisFilters.AtPlanningVersion(current),
            replacement,
            cancellationToken: cancellationToken);
        if (replace.ModifiedCount != 1)
            return new RedisDeletionConflict(current.Id);

        await recordRetention(
            new RecordResourceRetentionRequest(
                current.TenantId,
                RedisResourceDeployment.ResourceType,
                current.Id,
                keptUntil),
            session,
            cancellationToken);
        // A placement that still waits for its namespace publishes nothing on a stop.
        await storeOutboxWrites(session, [OutboxWrite.Create(current.ToUpdateEvent(replacement))], cancellationToken);
        return new RedisDeletionStarted();
    }
}
