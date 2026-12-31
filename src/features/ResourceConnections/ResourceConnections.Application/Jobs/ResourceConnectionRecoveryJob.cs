// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Hangfire;
using Microsoft.Extensions.Logging;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Kubernetes;
using Pole.Features.ResourceConnections.Application.Reconciliation;
using Pole.Features.ResourceConnections.Application.Recovery;
using Pole.Features.ResourceConnections.Domain;

namespace Pole.Features.ResourceConnections.Application.Jobs;

public sealed class ResourceConnectionRecoveryJob(
    LoadResourceConnectionRecoveryPage loadPage,
    LoadResourceConnectionTombstoneRecoveryPage loadTombstones,
    ResumeResourceConnection resume,
    ResourceConnectionReconciler reconciler,
    IResourceConnectionPolicyTarget policyTarget,
    ILogger<ResourceConnectionRecoveryJob> logger
)
{
    private const int PageSize = 100;

    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    public async Task RecoverAsync(CancellationToken cancellationToken = default)
    {
        string? afterId = null;
        while (true)
        {
            var page = await loadPage(afterId, PageSize, cancellationToken);
            if (page.Count == 0)
                break;
            foreach (var connection in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (connection.Lifecycle is SuspendedResourceConnection { WaitsForRestore: false })
                    await TryResumeAsync(connection, cancellationToken);
                await reconciler.ReconcileAsync(
                    connection.TenantId,
                    connection.Id,
                    connection.Generation,
                    cancellationToken);
            }

            afterId = page[^1].Id;
        }

        afterId = null;
        while (true)
        {
            var page = await loadTombstones(afterId, PageSize, cancellationToken);
            if (page.Count == 0)
                return;
            foreach (var tombstone in page)
            foreach (var snapshot in tombstone.Targets)
            {
                var outcome = await policyTarget.DeleteTombstoneAsync(tombstone, snapshot, cancellationToken);
                if (outcome.FailureCode() is { } failureCode)
                    logger.LogWarning(
                        "Connection tombstone {ConnectionId} cleanup retry failed for target {TargetId}: {Reason}",
                        tombstone.Id,
                        snapshot.TargetId,
                        failureCode);
            }

            afterId = page[^1].Id;
        }
    }

    /// <summary>One connection that cannot be opened must not stop the cleanup of all others.</summary>
    private async Task TryResumeAsync(ResourceConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await resume(connection, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(
                exception,
                "Suspended connection {ConnectionId} of tenant {TenantId} could not be opened again.",
                connection.Id,
                connection.TenantId);
        }
    }
}
