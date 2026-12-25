// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Pole.Features.Core.Kubernetes;

/// <summary>Passes of one loop over items on several deployment targets.</summary>
/// <remarks>
///     It remembers when each item last started, so it must live longer than one pass, and each loop needs its own. A
///     restart loses this memory, and then every item counts as new.
/// </remarks>
/// <typeparam name="TLoop">The loop that owns the passes.</typeparam>
public sealed class KubernetesTargetPass<TLoop>(
    TimeProvider time,
    ILogger<TLoop> logger
)
{
    /// <summary>After this time a target starts no further item in the same pass.</summary>
    public static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, long> _lastStarts = new(StringComparer.Ordinal);
    private long _starts;

    /// <summary>
    ///     Handles the targets side by side and the items of one target one after another, so a target that does not
    ///     answer cannot hold up the others. Returns when every target is done; the next pass may start only then.
    /// </summary>
    /// <remarks>
    ///     New items come first, and among them those that remove access; otherwise their order is random. Then come the
    ///     others, beginning with the one that started longest ago. Every pass starts at least one item of each target,
    ///     so an item waits for at most as many passes as its target has items, not counting new items.
    /// </remarks>
    /// <param name="items">Everything that this pass should handle.</param>
    /// <param name="deploymentTargetId">The target of an item.</param>
    /// <param name="key">
    ///     Identifies an item in later passes. It contains the kind of work, so that another kind counts as new.
    /// </param>
    /// <param name="removesAccess">Whether a new item goes before other new items.</param>
    /// <param name="handle">Handles one item and reports its own errors. The pass waits for it, so its time should be limited.</param>
    /// <param name="cancellationToken">Stops the pass.</param>
    public Task RunAsync<T>(
        IEnumerable<T> items,
        Func<T, string> deploymentTargetId,
        Func<T, string> key,
        Func<T, bool> removesAccess,
        Func<T, Task> handle,
        CancellationToken cancellationToken)
    {
        var all = items.ToArray();
        var keys = all.Select(key).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _lastStarts.Keys.Where(started => !keys.Contains(started)))
            _lastStarts.TryRemove(gone, out _);

        return Task.WhenAll(
            all.GroupBy(deploymentTargetId, StringComparer.Ordinal)
                .Select(async target =>
                {
                    var remaining = target.ToArray();
                    Random.Shared.Shuffle(remaining);
                    // Both sorts are stable, and starts have different numbers, so only new items stay in random order.
                    remaining = remaining.OrderBy(item => _lastStarts.GetValueOrDefault(key(item)))
                        .ThenByDescending(removesAccess)
                        .ToArray();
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

                        // The start counts and not the result, so an item that keeps failing takes its turn like others.
                        _lastStarts[key(remaining[index])] = Interlocked.Increment(ref _starts);
                        await handle(remaining[index]);
                    }
                }));
    }
}
