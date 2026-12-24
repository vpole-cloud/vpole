// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Logging;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.ResourceGroups.Events;
using Pole.Observability;

namespace Pole.Features.ResourceGroups.Application.RuntimeCells;

/// <summary>Runs one attempt to provision a runtime cell or to verify the generation that it already serves.</summary>
public sealed class RuntimeCellReconciliationProgress(
    RuntimeCellLifecyclePersistence persistence,
    EnsureRuntimeCellNamespace ensureRuntimeCellNamespace,
    TimeProvider timeProvider,
    ILogger<RuntimeCellReconciliationProgress>? logger = null
)
{
    public async Task HandleAsync(
        RuntimeCellReconciliationRequestedEvent message,
        CancellationToken cancellationToken = default)
    {
        using var trace = TraceContext.Push(
            TraceContext.Create(message.EventCore.TraceId, message.EventCore.CorrelationId));
        var runtimeCell = await persistence.LoadAsync(
            message.EventCore.TenantId,
            message.RuntimeCellId,
            cancellationToken);
        if (runtimeCell is null || !IsCurrentAttempt(runtimeCell, message))
            return;

        var outcome = await EnsureAsync(runtimeCell, cancellationToken);
        await persistence.PersistReconciliationAsync(runtimeCell, message.Generation, outcome, cancellationToken);
    }

    private bool IsCurrentAttempt(RuntimeCell runtimeCell, RuntimeCellReconciliationRequestedEvent message) =>
        runtimeCell.DesiredGeneration == message.Generation && runtimeCell.State.Generation == message.Generation &&
        runtimeCell.ConsecutiveFailures == message.FailedAttempts && runtimeCell.State switch
        {
            ProvisioningRuntimeCellState => true,
            VerifyingRuntimeCellState verifying => verifying.NextCheckAtUtc is not { } due ||
                due <= timeProvider.GetUtcNow().UtcDateTime,
            _ => false,
        };

    /// <summary>
    ///     An API server that cannot be reached is a failed attempt too. Left as an exception, it would never be
    ///     counted, and a cell under verification would go on serving without a limit.
    /// </summary>
    private async Task<RuntimeCellEnsureOutcome> EnsureAsync(
        RuntimeCell runtimeCell,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ensureRuntimeCellNamespace(runtimeCell, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException ||
                                          exception is OperationCanceledException &&
                                          !cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(
                "Kubernetes could not be reached for runtime cell {RuntimeCellId}: {FailureType}",
                runtimeCell.Id,
                exception.GetType().Name);
            return new RuntimeCellNamespaceUnavailable(runtimeCell.KubernetesNamespace);
        }
    }
}
