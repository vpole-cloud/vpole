// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.RedisServices.Events;
using Pole.Features.Search.Contracts;

namespace Pole.Features.RedisServices.Application.Search;

public static class RedisServiceSearchProjection
{
    public static SearchSourceType SourceType { get; } = new(
        ResourceTypeId.Create("pole/redis"),
        "RedisService",
        2,
        RedisServicesPermissions.Read);

    public static SearchProjectionSnapshot Snapshot(
        string tenantId,
        string redisId,
        string name,
        string resourceGroupId,
        long resourceRevision) => new(
        new SearchProjectionIdentity(tenantId, SourceType.ResourceTypeId, redisId),
        name,
        resourceGroupId,
        null,
        [
            new SearchProjectionField(SearchProjectionFieldType.SourceId, redisId),
            new SearchProjectionField(SearchProjectionFieldType.Name, name),
        ],
        resourceRevision);
}

public sealed class AddRedisServiceToSearchOnRedisServiceCreatedConsumer(
    CreateSearchProjection createSearchProjection
) : IConsumer<RedisServiceCreatedEvent>
{
    public Task Consume(ConsumeContext<RedisServiceCreatedEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public Task Handle(RedisServiceCreatedEvent message, CancellationToken cancellationToken) => createSearchProjection(
        RedisServiceSearchProjection.Snapshot(
            message.EventCore.TenantId,
            message.RedisId,
            message.Name,
            message.ResourceGroupId,
            message.ResourceRevision),
        cancellationToken);
}

public sealed class UpdateRedisServiceInSearchOnRedisServiceUpdatedConsumer(
    UpdateSearchProjection updateSearchProjection
) : IConsumer<RedisServiceUpdatedEvent>
{
    public Task Consume(ConsumeContext<RedisServiceUpdatedEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public Task Handle(RedisServiceUpdatedEvent message, CancellationToken cancellationToken) => updateSearchProjection(
        RedisServiceSearchProjection.Snapshot(
            message.EventCore.TenantId,
            message.RedisId,
            message.Name,
            message.ResourceGroupId,
            message.ResourceRevision),
        cancellationToken);
}

public sealed class RemoveRedisServiceFromSearchOnRedisServiceDeletedConsumer(
    DeleteSearchProjection deleteSearchProjection
) : IConsumer<RedisServiceDeletedEvent>
{
    public Task Consume(ConsumeContext<RedisServiceDeletedEvent> context) => Handle(
        context.Message.EventCore.TenantId,
        context.Message.RedisId,
        context.Message.ResourceRevision,
        context.CancellationToken);

    public Task Handle(
        string tenantId,
        string redisId,
        long resourceRevision,
        CancellationToken cancellationToken) => deleteSearchProjection(
        new SearchProjectionIdentity(tenantId, RedisServiceSearchProjection.SourceType.ResourceTypeId, redisId),
        resourceRevision,
        cancellationToken);
}
