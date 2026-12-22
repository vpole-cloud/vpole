// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.WebServices.Application.Common;

/// <summary>
///     Repeats a mutation that read a deployment revision which the reconciler then advanced. Use it only when the
///     caller supplied no expected revision, and only when each attempt reloads its state and aborts its own
///     transaction on conflict.
/// </summary>
internal static class DeploymentRevisionRetry
{
    private const int MaxAttempts = 3;

    internal static async Task<TOutcome> RunAsync<TOutcome>(
        Func<CancellationToken, Task<TOutcome>> attempt,
        Func<TOutcome, bool> deploymentChanged,
        CancellationToken cancellationToken)
    {
        for (var remaining = MaxAttempts - 1;; remaining--)
        {
            var outcome = await attempt(cancellationToken);
            if (remaining == 0 || !deploymentChanged(outcome))
                return outcome;
        }
    }
}
