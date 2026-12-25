// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Pole.Features.Core.Kubernetes;

/// <summary>Passes of one loop over the items of all tenants on several deployment targets.</summary>
/// <remarks>
///     It remembers how long each item and each tenant has waited, so it must live longer than one pass, and each loop
///     needs its own. A restart loses this memory, and then every item counts as new.
/// </remarks>
/// <typeparam name="TLoop">The loop that owns the passes.</typeparam>
public sealed class KubernetesTargetPass<TLoop>(
    TimeProvider time,
    ILogger<TLoop> logger
)
{
    /// <summary>How many tenants of one target are handled at the same time.</summary>
    public const int TenantsAtATime = 4;

    /// <summary>After this time a target starts nothing more in the same pass.</summary>
    public static readonly TimeSpan TargetStartLimit = TimeSpan.FromSeconds(30);

    /// <summary>After this time a tenant starts no further item on a target in the same pass.</summary>
    public static readonly TimeSpan TenantStartLimit = TimeSpan.FromSeconds(10);

    /// <summary>When this time is over, the token of an item is cancelled.</summary>
    public static readonly TimeSpan ItemLimit = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, Turn> _items = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string DeploymentTargetId, string TenantId), Turn> _tenants = new();
    private long _lastNumber;

    /// <summary>
    ///     Handles the targets side by side, a few tenants of a target side by side, and the items of one tenant on a
    ///     target one after another. Returns when everything that started is done; the next pass may start only then.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         While every target has fewer than <see cref="TenantsAtATime" /> slow tenants, an item of another tenant
    ///         waits for its next turn at most <see cref="TenantStartLimit" /> plus <see cref="ItemLimit" />, and for
    ///         the turns of tenants that are not slow. The number of items of a slow tenant does not matter.
    ///     </para>
    ///     <para>
    ///         A target with more slow tenants can extend a pass to <see cref="TargetStartLimit" /> plus
    ///         <see cref="ItemLimit" />, and the next pass of all targets waits for that. On this target others can also
    ///         miss a pass. The tenant that missed one and has waited longest is then the first, so the wait depends on
    ///         the number of tenants that wait, and never on their items.
    ///     </para>
    ///     <para>
    ///         After that tenant come the ones with a new item that removes access, and then the one that started
    ///         longest ago.
    ///     </para>
    ///     <para>
    ///         Within a tenant, the item that was left out and has waited longest has the first turn. So an item waits
    ///         for at most one pass of its tenant more than the tenant had items waiting before it. Then come new items,
    ///         and among them those that remove access first, and then the item that started longest ago.
    ///     </para>
    /// </remarks>
    /// <param name="items">Everything that this pass should handle.</param>
    /// <param name="deploymentTargetId">The target of an item.</param>
    /// <param name="tenantId">The tenant that owns an item.</param>
    /// <param name="key">
    ///     Identifies an item in later passes. It contains the kind of work, so that another kind counts as new.
    /// </param>
    /// <param name="removesAccess">Whether a new item goes before other new items.</param>
    /// <param name="handle">
    ///     Handles one item and reports its own errors. Its token is cancelled at <see cref="ItemLimit" /> or when the
    ///     pass stops, and the pass waits until it ends.
    /// </param>
    /// <param name="cancellationToken">Stops the pass.</param>
    public Task RunAsync<T>(
        IEnumerable<T> items,
        Func<T, string> deploymentTargetId,
        Func<T, string> tenantId,
        Func<T, string> key,
        Func<T, bool> removesAccess,
        Func<T, CancellationToken, Task> handle,
        CancellationToken cancellationToken)
    {
        var all = items.ToArray();
        Forget(_items, all.Select(key).ToHashSet(StringComparer.Ordinal));
        Forget(_tenants, all.Select(item => (deploymentTargetId(item), tenantId(item))).ToHashSet());

        // New items get their numbers in this order, so among them a removal also has waited longer.
        Random.Shared.Shuffle(all);
        return Task.WhenAll(
            all.GroupBy(deploymentTargetId, StringComparer.Ordinal)
                .Select(target => RunTargetAsync(
                    target.Key,
                    target.GroupBy(tenantId, StringComparer.Ordinal)
                        .Select(tenant => Order(target.Key, tenant, key, removesAccess))
                        .ToArray(),
                    handle,
                    cancellationToken)));
    }

    private TenantWork<T> Order<T>(
        string deploymentTargetId,
        IGrouping<string, T> tenant,
        Func<T, string> key,
        Func<T, bool> removesAccess)
    {
        var waiting = tenant.OrderByDescending(removesAccess)
            .Select(item => new Entry<T>(item, _items.GetOrAdd(key(item), _ => new Turn(NextNumber()))))
            .ToArray();
        var reserved = LongestLeftOut(waiting.Select(entry => entry.Turn));
        return new TenantWork<T>(
            tenant.Key,
            _tenants.GetOrAdd((deploymentTargetId, tenant.Key), _ => new Turn(NextNumber())),
            waiting.Any(entry => !entry.Turn.Started && removesAccess(entry.Item)),
            // The sort is stable, so new items keep the order from above.
            waiting.OrderBy(entry => entry.Turn == reserved ? -1 : entry.Turn.Started ? entry.Turn.WaitingSince : 0)
                .ToArray());
    }

    private async Task RunTargetAsync<T>(
        string deploymentTargetId,
        TenantWork<T>[] tenants,
        Func<T, CancellationToken, Task> handle,
        CancellationToken cancellationToken)
    {
        var reserved = LongestLeftOut(tenants.Select(tenant => tenant.Turn));
        var queue = new ConcurrentQueue<TenantWork<T>>(
            tenants.OrderBy(tenant => tenant.Turn == reserved ? 0 : tenant.HasNewRemoval ? 1 : 2)
                .ThenBy(tenant => tenant.Turn.WaitingSince));
        var started = time.GetTimestamp();
        var leftOut = new ConcurrentQueue<TenantWork<T>>();

        await Task.WhenAll(Enumerable.Range(0, TenantsAtATime).Select(_ => RunTenantsAsync()));

        if (!leftOut.IsEmpty)
            logger.LogWarning(
                "Deployment target {DeploymentTargetId} is slow: {TenantCount} tenants with {ItemCount} items wait for the next pass.",
                deploymentTargetId,
                leftOut.Count,
                leftOut.Sum(tenant => tenant.Items.Length));

        async Task RunTenantsAsync()
        {
            while (queue.TryDequeue(out var tenant))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (time.GetElapsedTime(started) < TargetStartLimit)
                {
                    await RunTenantAsync(deploymentTargetId, tenant, started, handle, cancellationToken);
                    continue;
                }

                tenant.Turn.LeftOut = true;
                foreach (var (_, turn) in tenant.Items)
                    turn.LeftOut = true;
                leftOut.Enqueue(tenant);
            }
        }
    }

    private async Task RunTenantAsync<T>(
        string deploymentTargetId,
        TenantWork<T> tenant,
        long targetStarted,
        Func<T, CancellationToken, Task> handle,
        CancellationToken cancellationToken)
    {
        tenant.Turn.Start(NextNumber());
        var started = time.GetTimestamp();
        for (var index = 0; index < tenant.Items.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The first item always starts, so every pass of the tenant shortens the longest wait.
            if (index > 0 && (time.GetElapsedTime(started) >= TenantStartLimit ||
                    time.GetElapsedTime(targetStarted) >= TargetStartLimit))
            {
                foreach (var (_, leftOut) in tenant.Items[index..])
                    leftOut.LeftOut = true;
                logger.LogWarning(
                    "Tenant {TenantId} is slow on deployment target {DeploymentTargetId}: {ItemCount} of its items wait for the next pass.",
                    tenant.TenantId,
                    deploymentTargetId,
                    tenant.Items.Length - index);
                return;
            }

            var (item, turn) = tenant.Items[index];
            // The start counts and not the result, so an item that keeps failing takes its turn like others.
            turn.Start(NextNumber());
            using var limit = new CancellationTokenSource(ItemLimit, time);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
            await handle(item, either.Token);
        }
    }

    private static Turn? LongestLeftOut(IEnumerable<Turn> turns) =>
        turns.Where(turn => turn.LeftOut).MinBy(turn => turn.WaitingSince);

    private static void Forget<TKey>(ConcurrentDictionary<TKey, Turn> turns, HashSet<TKey> present)
        where TKey : notnull
    {
        foreach (var gone in turns.Keys.Where(known => !present.Contains(known)))
            turns.TryRemove(gone, out _);
    }

    private long NextNumber() => Interlocked.Increment(ref _lastNumber);

    private sealed record Entry<T>(
        T Item,
        Turn Turn
    );

    private sealed record TenantWork<T>(
        string TenantId,
        Turn Turn,
        bool HasNewRemoval,
        Entry<T>[] Items
    );

    /// <summary>
    ///     The wait of an item, or of a tenant on a target. Before the start of a pass only the pass changes it. During
    ///     the pass only the one that took the tenant from the queue does, and that one does one thing at a time.
    /// </summary>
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
