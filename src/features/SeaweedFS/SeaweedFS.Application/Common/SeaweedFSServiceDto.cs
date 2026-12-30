// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Common;

public sealed record SeaweedFSStorageDto(
    int SizeGb,
    string StorageProfileId
);

public sealed record SeaweedFSSpecDto(
    SeaweedFSMode Mode,
    SeaweedFSStorageDto Storage,
    string? ExistingPostgresId = null
);

public enum SeaweedFSLifecycleState { Prepared, Active, Deleting, Purging, Deleted }

public sealed record SeaweedFSServiceDto(
    string Id,
    string Name,
    string ResourceGroupId,
    SeaweedFSSpecDto Spec,
    ImmutableHashSet<string> Tags,
    PlacementSummaryDto? Placement,
    long Revision,
    SeaweedFSLifecycleState Lifecycle,
    DateTime? DeletionRequestedAtUtc,
    DateTime? DeletionDeadlineUtc,
    GitResourceStatus? GitOps = null
);

public sealed record SeaweedFSBucketDto(
    string Id,
    string SeaweedFSId,
    string Name,
    string SecretId,
    long Revision,
    SeaweedFSLifecycleState Lifecycle,
    DateTime? DeletionRequestedAtUtc,
    DateTime? DeletionDeadlineUtc
);

public static class SeaweedFSDtoExtensions
{
    public static SeaweedFSLifecycleState State(this SeaweedFSLifecycle lifecycle) => lifecycle switch
    {
        PreparedSeaweedFSLifecycle => SeaweedFSLifecycleState.Prepared,
        ActiveSeaweedFSLifecycle => SeaweedFSLifecycleState.Active,
        DeletingSeaweedFSLifecycle => SeaweedFSLifecycleState.Deleting,
        PurgingSeaweedFSLifecycle => SeaweedFSLifecycleState.Purging,
        DeletedSeaweedFSLifecycle => SeaweedFSLifecycleState.Deleted,
        _ => throw new ArgumentOutOfRangeException(nameof(lifecycle))
    };

    public static DateTime? RequestedAt(this SeaweedFSLifecycle lifecycle) => lifecycle switch
    {
        DeletingSeaweedFSLifecycle deleting => deleting.RequestedAtUtc,
        PurgingSeaweedFSLifecycle purging => purging.RequestedAtUtc,
        _ => null
    };

    public static DateTime? Deadline(this SeaweedFSLifecycle lifecycle) => lifecycle switch
    {
        DeletingSeaweedFSLifecycle deleting => deleting.DeletionDeadlineUtc,
        PurgingSeaweedFSLifecycle purging => purging.DeletionDeadlineUtc,
        _ => null
    };

    public static SeaweedFSServiceDto ToDto(this SeaweedFSService resource, PlacementSummaryDto? placement = null) =>
        new(
            resource.Id,
            resource.Name,
            resource.ResourceGroupId,
            new(
                resource.Spec.Mode,
                new(resource.Spec.Storage.SizeGb, resource.Spec.Storage.StorageProfileId),
                (resource.Spec.Metadata as ExistingPostgresSeaweedFSMetadata)?.PostgresId),
            resource.Tags,
            placement,
            resource.Revision,
            resource.Lifecycle.State(),
            resource.Lifecycle.RequestedAt(),
            resource.Lifecycle.Deadline());

    public static SeaweedFSBucketDto ToDto(this SeaweedFSBucket bucket) => new(
        bucket.Id,
        bucket.SeaweedFSId,
        bucket.Name,
        bucket.SecretId,
        bucket.Revision,
        bucket.Lifecycle.State(),
        bucket.Lifecycle.RequestedAt(),
        bucket.Lifecycle.Deadline());
}
