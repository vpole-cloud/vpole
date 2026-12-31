// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Events.Abstractions;

namespace Pole.Features.SeaweedFS.Events;

[EntityName("pole.seaweedfs/v1/seaweedfs-service-changed")]
public sealed record SeaweedFSServiceChangedEvent(
    string SeaweedFSId,
    string Name,
    string ResourceGroupId,
    long ResourceRevision,
    string Operation,
    EventCore EventCore,
    string? BucketId = null
) : IPoleEvent;

/// <summary>Stable values of <see cref="SeaweedFSServiceChangedEvent.Operation" />.</summary>
public static class SeaweedFSChangeOperations
{
    public const string Updated = "Updated";
    public const string Activated = "Activated";
    public const string Deleted = "Deleted";
    public const string Restored = "Restored";
    public const string ErasureRequested = "ErasureRequested";
    public const string PurgeStarted = "PurgeStarted";
    public const string Purged = "Purged";
    public const string BucketCreated = "BucketCreated";
    public const string BucketDeleted = "BucketDeleted";
    public const string BucketRestored = "BucketRestored";
    public const string BucketErasureRequested = "BucketErasureRequested";
    public const string BucketCredentialsRotated = "BucketCredentialsRotated";
    public const string BucketPurgeStarted = "BucketPurgeStarted";
    public const string BucketPurged = "BucketPurged";
}
