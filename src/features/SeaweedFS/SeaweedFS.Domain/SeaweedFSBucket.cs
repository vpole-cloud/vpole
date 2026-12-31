// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;

namespace Pole.Features.SeaweedFS.Domain;

public sealed record SeaweedFSBucket(
    [property: BsonId, BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string SeaweedFSId,
    string Name,
    string SecretId,
    long Revision,
    SeaweedFSLifecycle Lifecycle,
    bool ReservesName
) : ITenantOwned
{
    public static SeaweedFSBucket Create(
        string tenantId,
        string seaweedFSId,
        string name,
        string secretId)
    {
        if (!ObjectId.TryParse(tenantId, out _) || !ObjectId.TryParse(seaweedFSId, out _) ||
            !ObjectId.TryParse(secretId, out _))
            throw new ArgumentException("SeaweedFS bucket identities must be ObjectIds.");
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new(
            ObjectId.GenerateNewId().ToString(),
            tenantId,
            seaweedFSId,
            name,
            secretId,
            1,
            new ActiveSeaweedFSLifecycle(),
            true);
    }

    public bool IsActive => Lifecycle is ActiveSeaweedFSLifecycle;

    /// <summary>A rotation advances the revision so reconciliation projects the new credential version.</summary>
    public SeaweedFSBucket RotateCredentials()
    {
        EnsureActive();
        return NextRevision();
    }

    public SeaweedFSBucket BeginDeletion(DateTime nowUtc, TimeSpan retention)
    {
        EnsureActive();
        return NextRevision() with { Lifecycle = SeaweedFSLifecycleTransitions.BeginDeletion(nowUtc, retention) };
    }

    public SeaweedFSBucket Restore(DateTime nowUtc)
    {
        if (!Lifecycle.IsRestorable(nowUtc))
            throw new InvalidOperationException("SeaweedFS bucket is not restorable.");
        return NextRevision() with { Lifecycle = new ActiveSeaweedFSLifecycle() };
    }

    public SeaweedFSBucket EraseNow(DateTime nowUtc) => NextRevision() with { Lifecycle = Lifecycle.EraseNow(nowUtc) };

    /// <summary>
    /// A deleted bucket keeps the dates of its own deletion; an active bucket inherits the purge of its instance.
    /// </summary>
    public SeaweedFSBucket BeginPurge(PurgingSeaweedFSLifecycle? instancePurge = null) => Lifecycle switch
    {
        DeletingSeaweedFSLifecycle deleting => NextRevision() with { Lifecycle = deleting.BeginPurge() },
        ActiveSeaweedFSLifecycle when instancePurge is not null => NextRevision() with { Lifecycle = instancePurge },
        _ => throw new InvalidOperationException("SeaweedFS bucket cannot begin purge.")
    };

    public SeaweedFSBucket Tombstone(DateTime nowUtc)
    {
        if (Lifecycle is not PurgingSeaweedFSLifecycle)
            throw new InvalidOperationException("Only a purging SeaweedFS bucket can be tombstoned.");
        return NextRevision() with { Lifecycle = new DeletedSeaweedFSLifecycle(nowUtc), ReservesName = false };
    }

    private SeaweedFSBucket NextRevision() => this with { Revision = checked(Revision + 1) };

    private void EnsureActive()
    {
        if (Lifecycle is not ActiveSeaweedFSLifecycle)
            throw new InvalidOperationException("SeaweedFS bucket is not active.");
    }
}
