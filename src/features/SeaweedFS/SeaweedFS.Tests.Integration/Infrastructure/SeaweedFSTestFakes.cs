// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Pole.Features.Postgres.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Lifecycle;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Contracts;
using Pole.Mediator;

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

    public SeaweedFSTenantFakes? Find(string tenantId) => _tenants.GetValueOrDefault(tenantId);

    public SeaweedFSTenantFakes For(string tenantId) =>
        Find(tenantId) ?? throw new InvalidOperationException("No running case owns this tenant.");
}

/// <summary>An external contract fails until its case configures it; credentials and the placement use the real one.</summary>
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

    public PrepareManagedSecret? PrepareSecret { get; set; }

    public CreateBoundManagedSecret? CreateSecret { get; set; }

    public CreateResourceDeployment? CreatePlacement { get; set; }

    /// <summary>
    ///     Makes this tenant's audit writes fail after appending, so a test proves that the caller's transaction
    ///     rolls the record back rather than that nothing was written.
    /// </summary>
    public bool FailAuditWrites { get; set; }

    /// <summary>Replaces the mediator result of this tenant's next requests, to prove only its HTTP mapping.</summary>
    public object? MediatorOutcome { get; set; }

    private static Task<T> Unexpected<T>(string contract) => Task.FromException<T>(
        new InvalidOperationException($"The case did not configure {contract}."));
}

/// <summary>Uses the real mediator unless the requesting tenant's case configured an outcome.</summary>
internal sealed class SeaweedFSTestMediator(
    IMediator mediator,
    SeaweedFSTestFakes fakes
) : IMediator
{
    public Task<MediatorResult<TResponse>> Send<TResponse>(
        IMediatorRequest<TResponse> request,
        CancellationToken cancellationToken = default)
        where TResponse : notnull
    {
        if (request is not ITenantOperation { TenantId: { } tenantId } ||
            fakes.Find(tenantId)?.MediatorOutcome is not { } outcome)
            return mediator.Send(request, cancellationToken);
        return Task.FromResult(
            new MediatorResult<TResponse>(
                outcome is TResponse expected
                    ? expected
                    : throw new InvalidOperationException("The configured outcome belongs to another request.")));
    }
}
