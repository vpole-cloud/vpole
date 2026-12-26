// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Pole.Features.PrivateAccess.Contracts;

namespace Pole.Features.PrivateAccess.Runtime;

/// <summary>
///     Limits how long a gateway stays when Kubernetes does not answer the check of its isolation. The state is in
///     memory, so a restart or another replica starts the count again.
/// </summary>
public sealed class PrivateAccessIsolationGrace(
    TimeProvider time
)
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);
    public const int MinimumAttempts = 3;

    private readonly ConcurrentDictionary<(string TenantId, string DeploymentTargetId), Failures> _failures = new();

    /// <summary>Records a check without an answer.</summary>
    /// <returns>Whether the gateway may stay until the next check.</returns>
    public bool AllowsFailedCheck(PrivateAccessGatewayIdentity identity)
    {
        var failures = _failures.AddOrUpdate(
            Key(identity),
            _ => new Failures(time.GetTimestamp(), 1),
            (_, current) => current with { Attempts = Math.Min(current.Attempts + 1, MinimumAttempts) });
        return !failures.Withdrawn &&
            (failures.Attempts < MinimumAttempts || time.GetElapsedTime(failures.FirstTimestamp) < Limit);
    }

    /// <summary>
    ///     Records a clear answer against the gateway. A later check without an answer must not interrupt its removal.
    /// </summary>
    public void Withdraw(PrivateAccessGatewayIdentity identity) =>
        _failures[Key(identity)] = new Failures(time.GetTimestamp(), MinimumAttempts, true);

    /// <summary>Starts again after a successful check, or when the gateway was removed.</summary>
    public void Reset(PrivateAccessGatewayIdentity identity) => _failures.TryRemove(Key(identity), out _);

    private static (string TenantId, string DeploymentTargetId) Key(PrivateAccessGatewayIdentity identity) =>
        (identity.TenantId, identity.DeploymentTargetId);

    private sealed record Failures(
        long FirstTimestamp,
        int Attempts,
        bool Withdrawn = false
    );
}
