// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Pole.Features.Core.Kubernetes;

/// <summary>Passes of one loop over items on several deployment targets.</summary>
/// <remarks>
///     It remembers how long each item has waited, so it must live longer than one pass, and each loop needs its own. A
///     restart loses this memory, and then every item counts as new.
/// </remarks>
/// <typeparam name="TLoop">The loop that owns the passes.</typeparam>
public sealed class KubernetesTargetPass<TLoop>(
    TimeProvider time,
    ILogger<TLoop> logger
)
{
    /// <summary>
    ///     After this time a target starts no further item in the same pass, except the one that follows a reserved turn.
    /// </summary>
    public static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, Turn> _turns = new(StringComparer.Ordinal);
    private long _lastNumber;

    /// <summary>
    ///     Handles the targets side by side and the items of one target one after another, so a target that does not
    ///     answer cannot hold up the others. Returns when every target is done; the next pass may start only then.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         When the previous pass left out items of a target, the one of them that has waited longest has the first
    ///         turn. So the wait has a strict limit: at most one pass more than there were items waiting before it. That
    ///         one is a pass that new items can fill before the item was left out; later ones cannot extend the wait.
    ///     </para>
    ///     <para>
    ///         Then come new items, and among them those that remove access first; otherwise their order is random. The
    ///         others follow, beginning with the one that started longest ago. At least one item starts after the
    ///         reserved turn, even if that one needed the whole time, so a new removal does not wait for all older items.
    ///     </para>
    /// </remarks>
    /// <param name="items">Everything that this pass should handle.</param>
    /// <param name="deploymentTargetId">The target of an item.</param>
    /// <param name="key">
    ///     Identifies an item in later passes. It contains the kind of work, so that another kind counts as new.
    /// </param>
    /// <param name="removesAccess">Whether a new item goes before other new items.</param>
    /// <param name="handle">
    ///     Handles one item and reports its own errors. The pass waits for it, so its time should be limited.
    /// </param>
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
        foreach (var gone in _turns.Keys.Where(known => !keys.Contains(known)))
            _turns.TryRemove(gone, out _);

        return Task.WhenAll(
            all.GroupBy(deploymentTargetId, StringComparer.Ordinal)
                .Select(target => RunTargetAsync(target, key, removesAccess, handle, cancellationToken)));
    }

    private async Task RunTargetAsync<T>(
        IGrouping<string, T> target,
        Func<T, string> key,
        Func<T, bool> removesAccess,
        Func<T, Task> handle,
        CancellationToken cancellationToken)
    {
        var shuffled = target.ToArray();
        Random.Shared.Shuffle(shuffled);
        // New items get their numbers in this order, so among them a removal also has waited longer.
        var waiting = shuffled.OrderByDescending(removesAccess)
            .Select(item => (Item: item, Turn: _turns.GetOrAdd(key(item), _ => new Turn(NextNumber()))))
            .ToArray();
        var reserved = waiting.Select(entry => entry.Turn).Where(turn => turn.LeftOut).MinBy(turn => turn.WaitingSince);
        // The sort is stable, so new items keep the order from above.
        var ordered = waiting.OrderBy(entry => entry.Turn == reserved ? -1 :
                entry.Turn.Started ? entry.Turn.WaitingSince : 0)
            .ToArray();
        var alwaysStarted = reserved is null ? 1 : 2;
        var started = time.GetTimestamp();
        for (var index = 0; index < ordered.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (index >= alwaysStarted && time.GetElapsedTime(started) >= StartLimit)
            {
                foreach (var (_, leftOut) in ordered[index..])
                    leftOut.LeftOut = true;
                logger.LogWarning(
                    "Deployment target {DeploymentTargetId} is slow: {ItemCount} items wait for the next pass.",
                    target.Key,
                    ordered.Length - index);
                return;
            }

            var (item, turn) = ordered[index];
            // The start counts and not the result, so an item that keeps failing takes its turn like others.
            turn.Start(NextNumber());
            await handle(item);
        }
    }

    private long NextNumber() => Interlocked.Increment(ref _lastNumber);

    /// <summary>Only the target of the item changes it, and a target does one thing at a time.</summary>
    private sealed class Turn(
        long firstSeen
    )
    {
        /// <summary>Grows with time: the number of the last start or, before that, of the first pass that saw it.</summary>
        public long WaitingSince { get; private set; } = firstSeen;

        public bool Started { get; private set; }

        /// <summary>The previous pass had no time for it.</summary>
        public bool LeftOut { get; set; }

        public void Start(long number)
        {
            WaitingSince = number;
            Started = true;
            LeftOut = false;
        }
    }
}
