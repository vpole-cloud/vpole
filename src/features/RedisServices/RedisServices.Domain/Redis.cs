// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Features.Shared.Models;
using Pole.Multitenancy.Primitives;
using Pole.Workloads;

namespace Pole.Features.RedisServices.Domain;

public sealed record Redis(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string Name,
    string ResourceGroupId,
    RedisSpec Spec,
    ImmutableHashSet<string> Tags,
    ImmutableList<ServiceEvent> Events,
    long Revision,
    long PlanningFence,
    RedisLifecycle Lifecycle
) : IResourceGroupOwned
{
    /// <summary>A user or Git deleted it, and its data is kept or being erased. Nobody can use or configure it.</summary>
    public bool IsDeleted => Lifecycle is DeletingRedisLifecycle or PurgingRedisLifecycle;

    public Redis ActivatePrepared(ImmutableHashSet<string> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        if (Lifecycle is not (PreparedRedisLifecycle or ActiveRedisLifecycle))
            throw new InvalidOperationException("A deleting Redis service cannot be configured.");

        return this with
        {
            Tags = tags,
            Lifecycle = new ActiveRedisLifecycle(),
            Revision = checked(Revision + 1),
        };
    }

    /// <summary>Keeps the data of an active service until the deadline. A prepared one is due for its erasure at once.</summary>
    public Redis BeginDeletion(DateTime nowUtc, TimeSpan retention)
    {
        if (IsDeleted)
            return this;

        // A prepared service never stored data, and a restore would skip its Configure step.
        var window = RetentionWindow.Start(nowUtc, Lifecycle is PreparedRedisLifecycle ? TimeSpan.Zero : retention);
        return NextRevision(new DeletingRedisLifecycle(window.StartedAtUtc, window.EndsAtUtc));
    }

    public Redis Restore(DateTime nowUtc) => Lifecycle.IsRestorable(nowUtc)
        ? NextRevision(new ActiveRedisLifecycle())
        : throw new InvalidOperationException("The Redis service cannot be restored.");

    /// <summary>
    ///     The deadline becomes now, and the retention job erases the data as it does at every deadline. So there is one
    ///     way to erase, and after this nobody can restore.
    /// </summary>
    public Redis EraseNow(DateTime nowUtc) =>
        Lifecycle is DeletingRedisLifecycle deleting && Lifecycle.IsRestorable(nowUtc)
            ? NextRevision(deleting with { DeletionDeadlineUtc = deleting.Window.End(nowUtc).EndsAtUtc })
            : throw new InvalidOperationException("Only a deleted service that can still be restored can be erased.");

    public Redis BeginPurge(DateTime nowUtc) =>
        Lifecycle is DeletingRedisLifecycle deleting && deleting.Window.IsOver(nowUtc)
            ? NextRevision(new PurgingRedisLifecycle(deleting.RequestedAtUtc, deleting.DeletionDeadlineUtc))
            : throw new InvalidOperationException("Only a deleted service whose deadline has passed can be erased.");

    private Redis NextRevision(RedisLifecycle lifecycle) => this with
    {
        Lifecycle = lifecycle,
        Revision = checked(Revision + 1),
    };
}

public sealed record RedisSpec(
    Storage Storage
);

public sealed record Storage(
    int SizeGb,
    string StorageProfileId
);

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(
    typeof(PreparedRedisLifecycle),
    typeof(ActiveRedisLifecycle),
    typeof(DeletingRedisLifecycle),
    typeof(PurgingRedisLifecycle))]
public abstract record RedisLifecycle;

public sealed record PreparedRedisLifecycle : RedisLifecycle;

public sealed record ActiveRedisLifecycle : RedisLifecycle;

/// <summary>Stopped, with its data kept until the deadline.</summary>
public sealed record DeletingRedisLifecycle(
    DateTime RequestedAtUtc,
    DateTime DeletionDeadlineUtc
) : RedisLifecycle
{
    internal RetentionWindow Window => new(RequestedAtUtc, DeletionDeadlineUtc);
}

/// <summary>The deadline has passed, and the data is being erased. The document goes when that is confirmed.</summary>
public sealed record PurgingRedisLifecycle(
    DateTime RequestedAtUtc,
    DateTime DeletionDeadlineUtc
) : RedisLifecycle;

public static class RedisLifecycleRules
{
    /// <summary>A restore is possible only while the stored deadline has not passed.</summary>
    public static bool IsRestorable(this RedisLifecycle lifecycle, DateTime nowUtc) =>
        lifecycle is DeletingRedisLifecycle deleting && !deleting.Window.IsOver(nowUtc);

    /// <summary>The data waits for its erasure or is being erased, and nothing can bring it back.</summary>
    public static bool IsBeingErased(this RedisLifecycle lifecycle, DateTime nowUtc) =>
        lifecycle is PurgingRedisLifecycle ||
        (lifecycle is DeletingRedisLifecycle deleting && deleting.Window.IsOver(nowUtc));
}

public static class RedisFactory
{
    public static RedisCreateOptions DefaultCreateOptions =>
        new(
            Id: ObjectId.GenerateNewId().ToString(),
            Tags: ImmutableHashSet<string>.Empty,
            Events: ImmutableList<ServiceEvent>.Empty,
            Revision: 1,
            Lifecycle: new ActiveRedisLifecycle());

    public static Redis Create(
        string tenantId,
        string name,
        string resourceGroupId,
        RedisSpec spec,
        RedisCreateOptions options) => new(
        Id: options.Id,
        TenantId: tenantId,
        Name: RedisName.Require(name),
        ResourceGroupId: resourceGroupId,
        Spec: spec,
        Tags: options.Tags,
        Events: options.Events,
        Revision: options.Revision,
        PlanningFence: 0,
        Lifecycle: options.Lifecycle);

    public sealed record RedisCreateOptions(
        string Id,
        ImmutableHashSet<string> Tags,
        ImmutableList<ServiceEvent> Events,
        long Revision,
        RedisLifecycle Lifecycle
    );
}
