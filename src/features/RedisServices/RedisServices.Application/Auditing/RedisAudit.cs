// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Domain;

namespace Pole.Features.RedisServices.Application.Auditing;

/// <summary>
///     Redis audit actions. Values are stored for the storage size, storage profile and compute profile;
///     tags are recorded by field name only.
/// </summary>
internal static class RedisAudit
{
    public const string Namespace = "pole/redis";
    public const string Created = Namespace + ".created";
    public const string Updated = Namespace + ".updated";
    public const string DeletionRequested = Namespace + ".deletion-requested";
    public const string Restored = Namespace + ".restored";
    public const string ErasureRequested = Namespace + ".erasure-requested";
    public const string Purged = Namespace + ".purged";

    /// <summary>The job that erases deleted services.</summary>
    public const string RetentionComponent = "pole/redis-retention";

    public const string StorageSizeField = "storage.sizeGb";
    public const string StorageProfileField = "storage.profile";
    public const string ComputeProfileField = "computeProfile";
    public const string TagsField = "tags";

    private static readonly string[] ValueFields = [StorageSizeField, StorageProfileField, ComputeProfileField];

    public static TenantAuditActions Actions { get; } = new(
        Namespace,
        [
            new TenantAuditAction(Created, AuditVisibility.ResourceReaders, ValueFields),
            new TenantAuditAction(Updated, AuditVisibility.ResourceReaders, ValueFields),
            new TenantAuditAction(DeletionRequested, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(Restored, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(ErasureRequested, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(Purged, AuditVisibility.ResourceReaders, []),
        ]);

    /// <summary>A record whose actor the command's scope supplies through <see cref="IActorTransaction" />.</summary>
    public static ActorAuditEntry Entry(
        Redis redis,
        string actionId,
        IReadOnlyList<AuditChange>? changes = null) => new(actionId, [Subject(redis)], changes ?? []);

    /// <summary>The data is gone. No user is involved at that moment.</summary>
    public static AppendTenantAuditRecordRequest PurgedRecord(Redis redis) => new(
        redis.TenantId,
        Purged,
        new AuditSystemActor(RetentionComponent),
        [Subject(redis)],
        []);

    private static AuditSubject Subject(Redis redis) => new(
        RedisResourceDeployment.ResourceType.Value,
        redis.Id,
        redis.Name,
        redis.ResourceGroupId);

    /// <summary>Initial storage and compute of a new Redis service, named by profile display names.</summary>
    public static IReadOnlyList<AuditChange> CreationChanges(
        Redis created,
        string storageProfile,
        string computeProfile) =>
    [
        AuditChange.WithValues(
            StorageSizeField,
            null,
            created.Spec.Storage.SizeGb.ToString(CultureInfo.InvariantCulture)),
        AuditChange.WithValues(StorageProfileField, null, storageProfile),
        AuditChange.WithValues(ComputeProfileField, null, computeProfile),
    ];

    /// <summary>
    ///     The compute profile and tag changes of an accepted update; storage cannot change. Profiles are
    ///     compared by ID and recorded by display name, so a renamed profile is not a change.
    /// </summary>
    public static IReadOnlyList<AuditChange> UpdateChanges(
        Redis before,
        Redis after,
        (string Id, string Name) computeProfileBefore,
        (string Id, string Name) computeProfileAfter)
    {
        var changes = new List<AuditChange>();
        if (!string.Equals(computeProfileBefore.Id, computeProfileAfter.Id, StringComparison.Ordinal))
            changes.Add(
                AuditChange.WithValues(ComputeProfileField, computeProfileBefore.Name, computeProfileAfter.Name));
        if (!before.Tags.SetEquals(after.Tags))
            changes.Add(AuditChange.Named(TagsField));
        return changes;
    }
}
