// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ResourceConnections.Application.Kubernetes;
using Pole.Features.ResourceConnections.Domain;

namespace Pole.Tests.Integration.ResourceConnections;

/// <summary>A cluster that accepts every policy, except on the chosen targets.</summary>
internal sealed class FakePolicyTarget : IResourceConnectionPolicyTarget
{
    public readonly Dictionary<string, int> ApplyAttempts = new();
    public string? ApplyFailureTarget;
    public string? CleanupFailureTarget;
    public int TombstoneCleanupAttempts;

    public Task<ResourceConnectionPolicyApplyOutcome> ApplyAsync(
        ResourceConnection connection,
        ConnectionTargetSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ApplyAttempts[snapshot.TargetId] = ApplyAttempts.GetValueOrDefault(snapshot.TargetId) + 1;
        return Task.FromResult<ResourceConnectionPolicyApplyOutcome>(
            ApplyFailureTarget == snapshot.TargetId
                ? new ResourceConnectionPolicyTargetUnavailable()
                : new ResourceConnectionPolicySucceeded());
    }

    public Task<ResourceConnectionPolicyDeleteOutcome> DeleteAsync(
        ResourceConnection connection,
        ConnectionTargetSnapshot snapshot,
        CancellationToken cancellationToken = default) => Task.FromResult<ResourceConnectionPolicyDeleteOutcome>(
        CleanupFailureTarget == snapshot.TargetId
            ? new ResourceConnectionPolicyTargetUnavailable()
            : new ResourceConnectionPolicySucceeded());

    public Task<ResourceConnectionPolicyDeleteOutcome> DeleteTombstoneAsync(
        ResourceConnectionCleanupTombstone tombstone,
        ConnectionTargetSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        TombstoneCleanupAttempts++;
        return Task.FromResult<ResourceConnectionPolicyDeleteOutcome>(new ResourceConnectionPolicySucceeded());
    }
}
