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

        Assert.Equal(["removal"], await FullPassAsync(items));
        Assert.Equal(["other", "removal"], await FullPassAsync(items));
        Assert.Equal(["other"], await FullPassAsync(items));
        Assert.Equal(["removal", "other"], await FullPassAsync(items));
    }

    [Fact]
    public async Task Every_item_starts_within_as_many_passes_as_the_target_has_items()
    {
        var items = Enumerable.Range(0, 6).Select(index => new Item("slow", $"item-{index}", index < 2)).ToArray();

        for (var round = 0; round < 3; round++)
        {
            var started = new HashSet<string>(StringComparer.Ordinal);
            for (var pass = 0; pass < items.Length; pass++)
                started.UnionWith(await FullPassAsync(items));
            Assert.Equal(items.Length, started.Count);
        }
    }

    [Fact]
    public async Task New_removals_that_fill_every_pass_do_not_extend_the_wait_of_older_items()
    {
        Item first = new("slow", "first"), second = new("slow", "second");
        // The first item is new in the second pass, so it starts before the other one.
        await RunAsync([second], TimeSpan.Zero);
        await RunAsync([first, second], TimeSpan.Zero);

        Assert.Equal(["removal-1"], await FullPassAsync(first, second, Removal(1)));
        Assert.Equal(["first", "removal-2"], await FullPassAsync(first, second, Removal(2)));
        Assert.Equal(["second", "removal-3"], await FullPassAsync(first, second, Removal(3)));
        Assert.Equal(["first", "removal-4"], await FullPassAsync(first, second, Removal(4)));
    }

    [Fact]
    public async Task New_removals_that_fill_every_pass_do_not_extend_the_wait_of_an_item_that_never_started()
    {
        Item waiting = new("slow", "waiting");

        Assert.Equal(["removal-1"], await FullPassAsync(waiting, Removal(1)));
        Assert.Equal(["waiting", "removal-2"], await FullPassAsync(waiting, Removal(2)));
    }

    [Fact]
    public async Task New_removal_goes_first_when_nothing_was_left_out()
    {
        Item[] known = [new("slow", "a"), new("slow", "b")];
        await RunAsync(known, TimeSpan.Zero);

        Assert.Equal(["removal-1"], await FullPassAsync([.. known, Removal(1)]));
    }

    [Fact]
    public async Task Item_that_was_gone_is_new_again()
    {
        Item other = new("slow", "other"), waiting = new("slow", "waiting");
        await FullPassAsync(Removal(1));
        await FullPassAsync(other);

        // The removal started before and was gone, so it goes before the other new item.
        Assert.Equal(["removal-1"], await FullPassAsync(waiting, Removal(1)));
        await FullPassAsync(other);
        // The waiting item was left out and then gone, so it has no reserved turn.
        Assert.Equal(["removal-2"], await FullPassAsync(waiting, Removal(2)));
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

    private static Item Removal(int number) => new("slow", $"removal-{number}", true);

    /// <summary>Returns what one pass starts when every item takes the whole time.</summary>
    private async Task<IReadOnlyList<string>> FullPassAsync(params Item[] items)
    {
        _started.Clear();
        await RunAsync(items, KubernetesTargetPass<KubernetesTargetPassTests>.StartLimit);
        return [.. _started];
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
