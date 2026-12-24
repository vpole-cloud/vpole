// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Logging;

namespace Pole.Features.Core.Kubernetes;

/// <summary>One pass of a loop over items on several deployment targets.</summary>
public static class KubernetesTargetPass
{
    /// <summary>After this time a target starts no further item in the same pass.</summary>
    public static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Handles the targets side by side and the items of one target one after another, so a target that does not
    ///     answer cannot hold up the others. Returns when every target is done.
    /// </summary>
    /// <param name="items">Everything that this pass should handle.</param>
    /// <param name="deploymentTargetId">The target of an item.</param>
    /// <param name="order">
    ///     Lower values come first. Items with the same value have a random order, so that a pass that ends early does
    ///     not always leave out the same ones.
    /// </param>
    /// <param name="handle">Handles one item. It limits its own time and reports its own errors.</param>
    /// <param name="time">Measures <see cref="StartLimit" />.</param>
    /// <param name="logger">Receives the number of items that a target left out.</param>
    /// <param name="cancellationToken">Stops the pass.</param>
    public static Task RunAsync<T>(
        IEnumerable<T> items,
        Func<T, string> deploymentTargetId,
        Func<T, int> order,
        Func<T, Task> handle,
        TimeProvider time,
        ILogger logger,
        CancellationToken cancellationToken) => Task.WhenAll(
        items.GroupBy(deploymentTargetId, StringComparer.Ordinal)
            .Select(async target =>
            {
                var remaining = target.ToArray();
                Random.Shared.Shuffle(remaining);
                remaining = remaining.OrderBy(order).ToArray();
                var started = time.GetTimestamp();
                for (var index = 0; index < remaining.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (time.GetElapsedTime(started) >= StartLimit)
                    {
                        logger.LogWarning(
                            "Deployment target {DeploymentTargetId} is slow: {ItemCount} items wait for the next pass.",
                            target.Key,
                            remaining.Length - index);
                        return;
                    }

                    await handle(remaining[index]);
                }
            }));
}
