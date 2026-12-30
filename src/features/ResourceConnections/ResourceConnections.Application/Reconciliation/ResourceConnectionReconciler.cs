// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Kubernetes;
using Pole.Features.ResourceConnections.Domain;

namespace Pole.Features.ResourceConnections.Application.Reconciliation;

public sealed class ResourceConnectionReconciler(
    LoadResourceConnection loadConnection,
    IResourceConnectionPolicyTarget policyTarget,
    RecordResourceConnectionApply recordApply,
    RecordResourceConnectionReverificationFailure recordReverificationFailure,
    RecordResourceConnectionCleanup recordCleanup,
    RecordResourceConnectionCleanupVerificationFailure recordCleanupVerificationFailure,
    PurgeResourceConnectionIfComplete purgeIfComplete
)
{
    public async Task ReconcileAsync(
        string tenantId,
        string connectionId,
        long expectedGeneration,
        CancellationToken cancellationToken = default)
    {
        var connection = await loadConnection(tenantId, connectionId, cancellationToken);
        if (connection is null || connection.Generation != expectedGeneration)
            return;

        if (connection.Lifecycle is ActiveResourceConnection active)
        {
            foreach (var target in active.RetiringTargets)
                await CleanupAsync(
                    connection,
                    target.Snapshot,
                    target.Status is CompletedConnectionCleanup,
                    cancellationToken);
            await ApplyAsync(
                connection,
                active.Target.Snapshot,
                active.Target.Status is AppliedConnectionApply,
                cancellationToken);
        }
        else if (connection.Lifecycle is SuspendedResourceConnection suspended)
        {
            foreach (var target in suspended.Targets)
                await CleanupAsync(
                    connection,
                    target.Snapshot,
                    target.Status is CompletedConnectionCleanup,
                    cancellationToken);
        }
        else if (connection.Lifecycle is DeletingResourceConnection deleting)
        {
            foreach (var target in deleting.Targets)
                await CleanupAsync(
                    connection,
                    target.Snapshot,
                    target.Status is CompletedConnectionCleanup,
                    cancellationToken);
            await purgeIfComplete(connection, cancellationToken);
        }
    }

    private async Task ApplyAsync(
        ResourceConnection connection,
        ConnectionTargetSnapshot snapshot,
        bool wasApplied,
        CancellationToken cancellationToken)
    {
        var result = await policyTarget.ApplyAsync(connection, snapshot, cancellationToken);
        if (result is ResourceConnectionPolicyDesiredStateChanged)
            return;
        var failureCode = result.FailureCode();
        if (failureCode is null)
            await recordApply(
                connection.TenantId,
                connection.Id,
                connection.Generation,
                failureReason: null,
                cancellationToken);
        else if (wasApplied)
            await recordReverificationFailure(
                connection.TenantId,
                connection.Id,
                connection.Generation,
                connection.Revision,
                failureCode,
                cancellationToken);
        else
            await recordApply(
                connection.TenantId,
                connection.Id,
                connection.Generation,
                failureCode,
                cancellationToken);
    }

    private async Task CleanupAsync(
        ResourceConnection connection,
        ConnectionTargetSnapshot snapshot,
        bool wasCompleted,
        CancellationToken cancellationToken)
    {
        var result = await policyTarget.DeleteAsync(connection, snapshot, cancellationToken);
        if (result is ResourceConnectionPolicyDesiredStateChanged)
            return;
        var failureCode = result.FailureCode();
        if (failureCode is null)
            await recordCleanup(
                connection.TenantId,
                connection.Id,
                snapshot.PolicyLocation,
                connection.Generation,
                failureReason: null,
                cancellationToken);
        else if (wasCompleted)
            await recordCleanupVerificationFailure(
                connection.TenantId,
                connection.Id,
                snapshot.PolicyLocation,
                connection.Generation,
                connection.Revision,
                failureCode,
                cancellationToken);
        else
            await recordCleanup(
                connection.TenantId,
                connection.Id,
                snapshot.PolicyLocation,
                connection.Generation,
                failureCode,
                cancellationToken);
    }
}
