// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Pole.Features.Postgres.Contracts;
using Pole.Features.SeaweedFS.Application.Lifecycle;
using Pole.Features.Secrets.Contracts;

namespace Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;

/// <summary>
/// Routes external contracts to the calling tenant's case. Data left by an earlier case can therefore never reach
/// another case's fakes or call counts.
/// </summary>
public sealed class SeaweedFSTestFakes
{
    private readonly ConcurrentDictionary<string, SeaweedFSTenantFakes> _tenants = new(StringComparer.Ordinal);

    public SeaweedFSTenantFakes Add(string tenantId)
    {
        var fakes = new SeaweedFSTenantFakes();
        return _tenants.TryAdd(tenantId, fakes)
            ? fakes
            : throw new InvalidOperationException("A case must own a unique tenant.");
    }

    public void Remove(string tenantId) => _tenants.TryRemove(tenantId, out _);

    public SeaweedFSTenantFakes For(string tenantId) => _tenants.TryGetValue(tenantId, out var fakes)
        ? fakes
        : throw new InvalidOperationException("No running case owns this tenant.");
}

/// <summary>An external contract fails until its case configures it; credential creation uses the real one.</summary>
public sealed class SeaweedFSTenantFakes
{
    public ClaimPostgresManagedDatabase ClaimMetadata { get; set; } = (
        _, _,
        _) => Unexpected<ClaimPostgresManagedDatabaseOutcome>(nameof(ClaimMetadata));

    public EnsurePostgresManagedDatabase EnsureMetadata { get; set; } = (_, _) =>
        Unexpected<EnsurePostgresManagedDatabaseOutcome>(nameof(EnsureMetadata));

    public PurgePostgresManagedDatabase PurgeMetadata { get; set; } = (_, _) =>
        Unexpected<PurgePostgresManagedDatabaseOutcome>(nameof(PurgeMetadata));

    public PurgeSeaweedFSBucketData PurgeBucket { get; set; } = (_, _) =>
        Unexpected<PurgeSeaweedFSBucketDataOutcome>(nameof(PurgeBucket));

    public CreateBoundManagedSecret? CreateSecret { get; set; }

    private static Task<T> Unexpected<T>(string contract) =>
        Task.FromException<T>(new InvalidOperationException($"The case did not configure {contract}."));
}
