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

    [Fact]
    public async Task Slow_target_starts_nothing_after_the_limit_and_reports_what_it_left_out()
    {
        var handled = new ConcurrentQueue<Item>();
        Item[] items = [new("slow", 1), new("slow", 1), new("slow", 0), new("slow", 1), new("other", 0)];

        await RunAsync(
            items,
            item =>
            {
                handled.Enqueue(item);
                // The second item of the slow target reaches the limit.
                if (item.Target == "slow")
                    _clock.Advance(KubernetesTargetPass.StartLimit / 2);
                return Task.CompletedTask;
            });

        Assert.Equal([0, 1], handled.Where(item => item.Target == "slow").Select(item => item.Order));
        Assert.Single(handled, item => item.Target == "other");
        Assert.Equal("Deployment target slow is slow: 2 items wait for the next pass.", Assert.Single(_logger.Messages));
    }

    [Fact]
    public async Task Pass_waits_for_every_target_and_handles_one_item_of_a_target_at_a_time()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;

        var pass = RunAsync(
            [new("stalled", 0), new("stalled", 0), new("other", 0)],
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
            [new("any", 0)],
            _ => throw new InvalidOperationException("The pass was cancelled before it started."),
            new CancellationToken(true)));
    }

    private Task RunAsync(Item[] items, Func<Item, Task> handle, CancellationToken cancellationToken = default) =>
        KubernetesTargetPass.RunAsync(
            items,
            item => item.Target,
            item => item.Order,
            handle,
            _clock,
            _logger,
            cancellationToken);

    private sealed record Item(
        string Target,
        int Order
    );

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan time) => _ticks += time.Ticks;
    }

    private sealed class RecordingLogger : ILogger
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
