// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;
using Pole.Workloads;

namespace Pole.Features.SeaweedFS.Domain;

public enum SeaweedFSMode { SingleNode, Replicated }

public sealed record SeaweedFSStorage(
    int SizeGb,
    string StorageProfileId
)
{
    public const int MaximumSizeGb = 16_384;
}

public sealed record SeaweedFSSpec(
    SeaweedFSMode Mode,
    SeaweedFSStorage Storage,
    SeaweedFSMetadata Metadata
);

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(
    typeof(EmbeddedSeaweedFSMetadata),
    typeof(DedicatedPostgresSeaweedFSMetadata),
    typeof(ExistingPostgresSeaweedFSMetadata))]
public abstract record SeaweedFSMetadata;

public sealed record EmbeddedSeaweedFSMetadata : SeaweedFSMetadata;

public sealed record DedicatedPostgresSeaweedFSMetadata : SeaweedFSMetadata;

public sealed record ExistingPostgresSeaweedFSMetadata(
    string PostgresId
) : SeaweedFSMetadata;

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(
    typeof(PreparedSeaweedFSLifecycle),
    typeof(ActiveSeaweedFSLifecycle),
    typeof(DeletingSeaweedFSLifecycle),
    typeof(PurgingSeaweedFSLifecycle),
    typeof(DeletedSeaweedFSLifecycle))]
public abstract record SeaweedFSLifecycle;

/// <summary>Created by a GitOps Prepare step; inert until its declaration is configured.</summary>
public sealed record PreparedSeaweedFSLifecycle : SeaweedFSLifecycle;

public sealed record ActiveSeaweedFSLifecycle : SeaweedFSLifecycle;

public sealed record DeletingSeaweedFSLifecycle(
    DateTime RequestedAtUtc,
    DateTime DeletionDeadlineUtc
) : SeaweedFSLifecycle;

public sealed record PurgingSeaweedFSLifecycle(
    DateTime RequestedAtUtc,
    DateTime DeletionDeadlineUtc
) : SeaweedFSLifecycle;

public sealed record DeletedSeaweedFSLifecycle(
    DateTime DeletedAtUtc
) : SeaweedFSLifecycle;

public static class SeaweedFSLifecycleTransitions
{
    public static DeletingSeaweedFSLifecycle BeginDeletion(DateTime nowUtc, TimeSpan retention)
    {
        var window = RetentionWindow.Start(nowUtc, retention);
        return new(window.StartedAtUtc, window.EndsAtUtc);
    }

    /// <summary>Restoring is possible only while the stored deletion deadline has not passed.</summary>
    public static bool IsRestorable(this SeaweedFSLifecycle lifecycle, DateTime nowUtc) =>
        lifecycle is DeletingSeaweedFSLifecycle deleting && !deleting.Window().IsOver(nowUtc);

    public static bool IsPurgeDue(this SeaweedFSLifecycle lifecycle, DateTime nowUtc) =>
        lifecycle is DeletingSeaweedFSLifecycle deleting && deleting.Window().IsOver(nowUtc);

    /// <summary>The data waits for its erasure or is being erased, and nothing can bring it back.</summary>
    public static bool IsBeingErased(this SeaweedFSLifecycle lifecycle, DateTime nowUtc) =>
        lifecycle is PurgingSeaweedFSLifecycle || lifecycle.IsPurgeDue(nowUtc);

    /// <summary>
    ///     The deadline becomes now, and the retention job erases the data as it does at every deadline. So there is one way
    ///     to erase, and after this nobody can restore.
    /// </summary>
    public static DeletingSeaweedFSLifecycle EraseNow(this SeaweedFSLifecycle lifecycle, DateTime nowUtc)
    {
        if (lifecycle is not DeletingSeaweedFSLifecycle deleting || !lifecycle.IsRestorable(nowUtc))
            throw new InvalidOperationException("Only a deleted resource that can still be restored can be erased.");
        return deleting with { DeletionDeadlineUtc = deleting.Window().End(nowUtc).EndsAtUtc };
    }

    public static PurgingSeaweedFSLifecycle BeginPurge(this DeletingSeaweedFSLifecycle deleting) =>
        new(deleting.RequestedAtUtc, deleting.DeletionDeadlineUtc);

    private static RetentionWindow Window(this DeletingSeaweedFSLifecycle deleting) => new(
        deleting.RequestedAtUtc,
        deleting.DeletionDeadlineUtc);
}

public sealed record SeaweedFSService(
    [property: BsonId, BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string Name,
    string ResourceGroupId,
    SeaweedFSSpec Spec,
    ImmutableHashSet<string> Tags,
    string AdminSecretId,
    long Revision,
    long PlanningFence,
    SeaweedFSLifecycle Lifecycle,
    SeaweedFSQuotaCharge QuotaCharge,
    bool ReservesName
) : IResourceGroupOwned
{
    public bool IsActive => Lifecycle is ActiveSeaweedFSLifecycle;

    /// <summary>Activates a prepared instance, or replaces the tags of an active one.</summary>
    public SeaweedFSService ActivatePrepared(ImmutableHashSet<string> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        if (Lifecycle is not (PreparedSeaweedFSLifecycle or ActiveSeaweedFSLifecycle))
            throw new InvalidOperationException("A deleted SeaweedFS instance cannot be configured.");
        return NextRevision() with { Tags = tags, Lifecycle = new ActiveSeaweedFSLifecycle() };
    }

    /// <summary>Bucket changes advance the instance revision so the deployment applies them.</summary>
    public SeaweedFSService NextRevision() => this with { Revision = checked(Revision + 1) };

    /// <summary>Starts retained deletion of an active instance, or of a prepared one removed from its source.</summary>
    public SeaweedFSService BeginDeletion(DateTime nowUtc, TimeSpan retention)
    {
        if (Lifecycle is not (ActiveSeaweedFSLifecycle or PreparedSeaweedFSLifecycle))
            return this;
        // A prepared instance never stored data, so its deletion is due at once and cannot be restored into an
        // instance that skipped its Configure step.
        var effectiveRetention = Lifecycle is PreparedSeaweedFSLifecycle ? TimeSpan.Zero : retention;
        return NextRevision() with
        {
            Lifecycle = SeaweedFSLifecycleTransitions.BeginDeletion(nowUtc, effectiveRetention)
        };
    }

    public SeaweedFSService Restore(DateTime nowUtc)
    {
        if (!Lifecycle.IsRestorable(nowUtc))
            throw new InvalidOperationException("SeaweedFS instance is not restorable.");
        return NextRevision() with { Lifecycle = new ActiveSeaweedFSLifecycle() };
    }

    public SeaweedFSService EraseNow(DateTime nowUtc) => NextRevision() with { Lifecycle = Lifecycle.EraseNow(nowUtc) };

    public SeaweedFSService BeginPurge()
    {
        if (Lifecycle is not DeletingSeaweedFSLifecycle deleting)
            throw new InvalidOperationException("Only a deleting SeaweedFS instance can begin purge.");
        return NextRevision() with { Lifecycle = deleting.BeginPurge() };
    }

    /// <summary>
    /// After the purge deadline plus <paramref name="timeout" />, cleanup stops waiting for the operator to delete each
    /// bucket through the filer: deleting the instance and its reclaimable volumes destroys the bucket data anyway.
    /// </summary>
    public bool IsNativeCleanupExpired(DateTime nowUtc, TimeSpan timeout) =>
        Lifecycle is PurgingSeaweedFSLifecycle purging && nowUtc >= NativeCleanupDeadline(purging, timeout);

    public static DateTime NativeCleanupDeadline(PurgingSeaweedFSLifecycle purging, TimeSpan timeout) =>
        purging.DeletionDeadlineUtc.Add(timeout);

    public SeaweedFSService Tombstone(DateTime nowUtc)
    {
        if (Lifecycle is not PurgingSeaweedFSLifecycle)
            throw new InvalidOperationException("Only a purging SeaweedFS instance can be tombstoned.");
        return NextRevision() with { Lifecycle = new DeletedSeaweedFSLifecycle(nowUtc), ReservesName = false };
    }
}

public static class SeaweedFSFactory
{
    public static SeaweedFSService Create(
        string tenantId,
        string name,
        string resourceGroupId,
        SeaweedFSSpec spec,
        ImmutableHashSet<string> tags,
        string adminSecretId,
        SeaweedFSQuotaCharge quotaCharge,
        string? id = null,
        bool prepared = false)
    {
        if (!ObjectId.TryParse(tenantId, out _) || !ObjectId.TryParse(resourceGroupId, out _) ||
            !ObjectId.TryParse(adminSecretId, out _))
            throw new ArgumentException("SeaweedFS identities must be ObjectIds.");
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(spec.Storage);
        ArgumentNullException.ThrowIfNull(spec.Metadata);
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(quotaCharge);
        if (quotaCharge.CpuMillis <= 0 || quotaCharge.MemoryMi <= 0 || quotaCharge.Instances <= 0 ||
            quotaCharge.StorageGb <= 0)
            throw new ArgumentException("Physical quota charge must be positive.", nameof(quotaCharge));
        if ((spec.Mode == SeaweedFSMode.SingleNode && spec.Metadata is not EmbeddedSeaweedFSMetadata) ||
            (spec.Mode == SeaweedFSMode.Replicated && spec.Metadata is EmbeddedSeaweedFSMetadata) ||
            (spec.Metadata is ExistingPostgresSeaweedFSMetadata existing &&
                !ObjectId.TryParse(existing.PostgresId, out _)))
            throw new ArgumentException("Metadata topology does not match SeaweedFS mode.", nameof(spec));
        if (!Enum.IsDefined(spec.Mode) || spec.Storage.SizeGb is < 1 or > SeaweedFSStorage.MaximumSizeGb ||
            !ObjectId.TryParse(spec.Storage.StorageProfileId, out _))
            throw new ArgumentException("Invalid SeaweedFS specification.", nameof(spec));
        if (id is not null && !ObjectId.TryParse(id, out _))
            throw new ArgumentException("SeaweedFS identities must be ObjectIds.", nameof(id));
        return new(
            id ?? ObjectId.GenerateNewId().ToString(),
            tenantId,
            SeaweedFSName.Require(name),
            resourceGroupId,
            spec,
            tags,
            adminSecretId,
            1,
            0,
            prepared ? new PreparedSeaweedFSLifecycle() : new ActiveSeaweedFSLifecycle(),
            quotaCharge,
            true);
    }
}

public sealed record SeaweedFSQuotaCharge(
    long CpuMillis,
    long MemoryMi,
    long Instances,
    long StorageGb
);
