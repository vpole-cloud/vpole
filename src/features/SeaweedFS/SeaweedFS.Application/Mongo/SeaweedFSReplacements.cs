// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Mongo;

/// <summary>
///     Every replacement of an instance or bucket, fenced on the revision that was read. An instance's group decides who
///     can read and change it and its buckets, so a replacement never moves an instance to another group or a bucket
///     to another instance.
/// </summary>
internal static class SeaweedFSReplacements
{
    public static Task<ReplaceOneResult> ReplaceAtRevisionAsync(
        this IMongoCollection<SeaweedFSService> services,
        IClientSessionHandle session,
        SeaweedFSService current,
        SeaweedFSService replacement,
        CancellationToken ct)
    {
        EnsureSameOwnership(current, replacement);
        return services.ReplaceOneAsync(
            session,
            SeaweedFSFilters.AtRevision(current),
            replacement,
            cancellationToken: ct);
    }

    public static Task<ReplaceOneResult> ReplaceAtRevisionAsync(
        this IMongoCollection<SeaweedFSBucket> buckets,
        IClientSessionHandle session,
        SeaweedFSBucket current,
        SeaweedFSBucket replacement,
        CancellationToken ct)
    {
        EnsureSameOwnership(current, replacement);
        return buckets.ReplaceOneAsync(
            session,
            SeaweedFSFilters.BucketAtRevision(current),
            replacement,
            cancellationToken: ct);
    }

    public static void EnsureSameOwnership(SeaweedFSService current, SeaweedFSService replacement)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(replacement);
        if (!string.Equals(current.TenantId, replacement.TenantId, StringComparison.Ordinal) ||
            !string.Equals(current.Id, replacement.Id, StringComparison.Ordinal))
            throw new InvalidOperationException("A SeaweedFS replacement must preserve its tenant and identity.");
        if (!string.Equals(current.ResourceGroupId, replacement.ResourceGroupId, StringComparison.Ordinal))
            throw new InvalidOperationException("A SeaweedFS replacement must preserve its resource group.");
    }

    public static void EnsureSameOwnership(SeaweedFSBucket current, SeaweedFSBucket replacement)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(replacement);
        if (!string.Equals(current.TenantId, replacement.TenantId, StringComparison.Ordinal) ||
            !string.Equals(current.Id, replacement.Id, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "A SeaweedFS bucket replacement must preserve its tenant and identity.");
        if (!string.Equals(current.SeaweedFSId, replacement.SeaweedFSId, StringComparison.Ordinal))
            throw new InvalidOperationException("A SeaweedFS bucket replacement must preserve its instance.");
    }
}
