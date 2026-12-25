// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Pole.Features.Core.Kubernetes;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

public sealed class KubernetesTargetPassTests
{
    private readonly ManualClock _clock = new();
    private readonly RecordingLogger _logger = new();
    private readonly List<string> _started = [];
    private readonly KubernetesTargetPass<KubernetesTargetPassTests> _pass;

    public KubernetesTargetPassTests() => _pass = new KubernetesTargetPass<KubernetesTargetPassTests>(_clock, _logger);

    [Fact]
    public async Task Slow_target_starts_nothing_after_the_limit_and_reports_what_it_left_out()
    {
        await RunAsync(
            [new("slow", "a"), new("slow", "b"), new("slow", "removal", true), new("slow", "c")],
            // The second item reaches the limit.
            KubernetesTargetPass<KubernetesTargetPassTests>.StartLimit / 2);

        Assert.Equal(2, _started.Count);
        Assert.Equal("removal", _started[0]);
        Assert.Equal("Deployment target slow is slow: 2 items wait for the next pass.", Assert.Single(_logger.Messages));
    }

    [Fact]
    public async Task Removal_that_fills_every_pass_takes_its_turn()
    {
        Item[] items = [new("slow", "removal", true), new("slow", "other")];

        for (var pass = 0; pass < 4; pass++)
            await RunAsync(items, KubernetesTargetPass<KubernetesTargetPassTests>.StartLimit);

        Assert.Equal(["removal", "other", "removal", "other"], _started);
    }

    [Fact]
    public async Task Every_item_starts_within_as_many_passes_as_the_target_has_items()
    {
        var items = Enumerable.Range(0, 6).Select(index => new Item("slow", $"item-{index}", index < 2)).ToArray();

        for (var round = 0; round < 3; round++)
        {
            _started.Clear();
            for (var pass = 0; pass < items.Length; pass++)
                await RunAsync(items, KubernetesTargetPass<KubernetesTargetPassTests>.StartLimit);
            Assert.Equal(items.Select(item => item.Key), _started.Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task New_removal_goes_first()
    {
        Item[] known = [new("slow", "a"), new("slow", "b")];
        await RunAsync(known, TimeSpan.Zero);
        _started.Clear();

        await RunAsync(
            [.. known, new("slow", "removal", true)],
            KubernetesTargetPass<KubernetesTargetPassTests>.StartLimit);

        Assert.Equal(["removal"], _started);
    }

    [Fact]
    public async Task Item_that_was_gone_is_new_again()
    {
        var limit = KubernetesTargetPass<KubernetesTargetPassTests>.StartLimit;
        Item a = new("slow", "a"), b = new("slow", "b"), c = new("slow", "c");

        // Each pass has time for one item. In the last one, b has waited longest, but a was gone in between.
        foreach (var items in new Item[][] { [b], [a, b], [c, b], [a, b] })
            await RunAsync(items, limit);

        Assert.Equal(["b", "a", "c", "a"], _started);
    }

    [Fact]
    public async Task Pass_waits_for_every_target_and_handles_one_item_of_a_target_at_a_time()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;

        var pass = RunAsync(
            [new("stalled", "a"), new("stalled", "b"), new("other", "c")],
            async item =>
            {
                if (item.Target == "other")
                {
                    otherDone.SetResult();
                    return;
                }

                Interlocked.Increment(ref started);
                await release.Task;
            });

        await otherDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(pass.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref started));
        release.SetResult();
        await pass.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, started);
        Assert.Empty(_logger.Messages);
    }

    [Fact]
    public async Task Cancelled_pass_starts_nothing()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(
            [new("any", "a")],
            _ => throw new InvalidOperationException("The pass was cancelled before it started."),
            new CancellationToken(true)));
    }

    /// <summary>Records the order of one target, where every item takes the same time.</summary>
    private Task RunAsync(Item[] items, TimeSpan duration) => RunAsync(
        items,
        item =>
        {
            _started.Add(item.Key);
            _clock.Advance(duration);
            return Task.CompletedTask;
        });

    private Task RunAsync(Item[] items, Func<Item, Task> handle, CancellationToken cancellationToken = default) =>
        _pass.RunAsync(
            items,
            item => item.Target,
            item => item.Key,
            item => item.RemovesAccess,
            handle,
            cancellationToken);

    private sealed record Item(
        string Target,
        string Key,
        bool RemovesAccess = false
    );

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan time) => _ticks += time.Ticks;
    }

    private sealed class RecordingLogger : ILogger<KubernetesTargetPassTests>
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }
}
