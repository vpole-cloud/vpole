// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.GitOps.Contracts;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.StorageProfiles.Contracts;

namespace Pole.Features.RedisServices.Application.Common;

public sealed record RedisDto(
    string Id,
    string Name,
    string ResourceGroupId,
    RedisSpecDto Spec,
    ImmutableHashSet<string> Tags,
    PlacementSummaryDto? Placement,
    long Revision,
    string Lifecycle,
    DateTime? DeletionRequestedAtUtc,
    DateTime? DeletionDeadlineUtc,
    GitResourceStatus? GitOps
);

public sealed record RedisSpecDto(
    StorageDto Storage
);

public sealed record StorageDto(
    int SizeGb,
    string StorageProfileId,
    ResolvedStorageProfileDto? Profile = null
);

public static class RedisDtoExtensions
{
    public static RedisDto ToDto(this Redis redis, PlacementSummaryDto? placement = null) => new(
        redis.Id,
        redis.Name,
        redis.ResourceGroupId,
        redis.Spec.ToDto(),
        redis.Tags,
        placement,
        redis.Revision,
        redis.Lifecycle switch
        {
            PreparedRedisLifecycle => "Prepared",
            ActiveRedisLifecycle => "Active",
            DeletingRedisLifecycle => "Deleting",
            PurgingRedisLifecycle => "Purging",
            _ => throw new ArgumentOutOfRangeException(nameof(redis)),
        },
        redis.Lifecycle switch
        {
            DeletingRedisLifecycle deleting => deleting.RequestedAtUtc,
            PurgingRedisLifecycle purging => purging.RequestedAtUtc,
            _ => null,
        },
        redis.Lifecycle switch
        {
            DeletingRedisLifecycle deleting => deleting.DeletionDeadlineUtc,
            PurgingRedisLifecycle purging => purging.DeletionDeadlineUtc,
            _ => null,
        },
        null);

    private static RedisSpecDto ToDto(this RedisSpec spec) => new(spec.Storage.ToDto());

    private static StorageDto ToDto(this Storage storage) => new(storage.SizeGb, storage.StorageProfileId);
}
