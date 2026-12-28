// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Destinations;

public sealed record TelemetrySecretAccessApplied;

public union ApplyTelemetrySecretAccessOutcome(TelemetrySecretAccessApplied, TelemetryDestinationSecretAccessDenied);

/// <summary>
///     Keeps a destination's grants equal to the Secret keys its settings name, in the destination's transaction. A
///     grant that was detached by hand is given again.
/// </summary>
public sealed class TelemetryDestinationSecretAccess(
    GrantConsumerSecretAccess grant,
    ReleaseConsumerSecretAccess release
)
{
    public async Task<ApplyTelemetrySecretAccessOutcome> ApplyAsync(
        TelemetryDestination? before,
        TelemetryDestination after,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var desired = KeysBySecret(after.Settings);
        // A grant is for an exact set of keys, so a changed set is released before it is granted again.
        foreach (var (secretId, keys) in KeysBySecret(before?.Settings))
            if ((!desired.TryGetValue(secretId, out var kept) || !kept.SequenceEqual(keys)) && await release(
                    new ConsumerSecretAccessReleaseRequest(
                        after.TenantId,
                        TelemetryResourceTypes.Destination,
                        after.Id,
                        secretId),
                    session,
                    ct) is ConsumerSecretAccessDenied)
                return new TelemetryDestinationSecretAccessDenied();

        foreach (var (secretId, keys) in desired)
            if (await grant(
                    new ConsumerSecretAccessRequest(
                        after.TenantId,
                        after.ResourceGroupId,
                        after.IsolationScopeId,
                        TelemetryResourceTypes.Destination,
                        after.Id,
                        secretId,
                        keys),
                    session,
                    ct) is not ConsumerSecretAccessGranted)
                return new TelemetryDestinationSecretAccessDenied();

        return new TelemetrySecretAccessApplied();
    }

    private static ImmutableSortedDictionary<string, ImmutableArray<string>> KeysBySecret(
        TelemetryDestinationSettings? settings) => (settings?.SecretKeys ?? [])
        .GroupBy(key => key.SecretId, StringComparer.Ordinal)
        .ToImmutableSortedDictionary(
            group => group.Key,
            group => group.Select(key => key.Key).ToImmutableArray(),
            StringComparer.Ordinal);
}
