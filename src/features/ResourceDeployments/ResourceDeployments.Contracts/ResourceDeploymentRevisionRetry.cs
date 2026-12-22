// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.ResourceDeployments.Contracts;

/// <summary>
///     Repeats a mutation whose transaction reported <see cref="ResourceDeploymentChanged" /> because the reconciler
///     advanced the deployment after the caller read it. Every attempt must reload all state it compares or writes,
///     recheck any expected revision the client sent, and abort its own transaction on conflict.
/// </summary>
public static class ResourceDeploymentRevisionRetry
{
    private const int MaxAttempts = 3;

    public static async Task<TOutcome> RunAsync<TOutcome>(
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
