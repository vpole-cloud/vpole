// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Pole.Features.Core.Kubernetes;
using Xunit;
using Pass = Pole.Features.Core.Kubernetes.KubernetesTargetPass<
    Pole.Tests.Integration.ResourceDeployments.KubernetesTargetPassTests>;

namespace Pole.Tests.Integration.ResourceDeployments;

public sealed class KubernetesTargetPassTests
{
    private readonly ManualClock _clock = new();
    private readonly RecordingLogger _logger = new();
    private readonly List<string> _started = [];
    private readonly Pass _pass;

    public KubernetesTargetPassTests() => _pass = new Pass(_clock, _logger);

    [Fact]
    public async Task Slow_target_starts_no_tenant_after_the_limit_and_reports_what_it_left_out()
    {
        await RunAsync(
            [
                new("slow", "a", Tenant: "a"), new("slow", "b", Tenant: "b"),
                new("slow", "removal", true, "removal"), new("slow", "c", Tenant: "c"),
            ],
            // The second item reaches the limit.
            Pass.TargetStartLimit / 2);

        Assert.Equal(2, _started.Count);
        Assert.Equal("removal", _started[0]);
        Assert.Equal(
            "Deployment target slow is slow: 2 tenants with 2 items wait for the next pass.",
            Assert.Single(_logger.Messages));
    }

    [Fact]
    public async Task Slow_tenant_starts_nothing_after_its_limit_and_reports_what_it_left_out()
    {
        await RunAsync(
            [new("any", "a"), new("any", "b"), new("any", "removal", true), new("any", "c")],
            Pass.TenantStartLimit / 2);

        Assert.Equal(2, _started.Count);
        Assert.Equal("removal", _started[0]);
        Assert.Equal(
            "Tenant tenant is slow on deployment target any: 2 of its items wait for the next pass.",
            Assert.Single(_logger.Messages));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(300)]
    public async Task Wait_of_another_tenant_does_not_depend_on_the_number_of_slow_items(int slowItems)
    {
        var duration = TimeSpan.FromSeconds(3);
        Item[] items =
        [
            .. Enumerable.Range(0, slowItems).Select(index => new Item("any", $"slow-{index}", Tenant: "slow")),
            new("any", "other", Tenant: "other"),
        ];
        var starts = new List<long>();

        for (var pass = 0; pass < 20; pass++)
            await RunAsync(
                items,
                (item, _) =>
                {
                    if (item.Key == "other")
                        starts.Add(_clock.GetTimestamp());
                    else
                        _clock.Advance(duration);
                    return Task.CompletedTask;
                });

        // Here everything runs on one thread, so the other tenant even waits for the slow one in the same pass.
        Assert.Equal(20, starts.Count);
        Assert.All(
            starts.Zip(starts.Skip(1), (previous, next) => _clock.GetElapsedTime(previous, next)),
            wait => Assert.InRange(wait, TimeSpan.Zero, Pass.TenantStartLimit + duration));
    }

    [Fact]
    public async Task Items_of_a_tenant_run_one_after_another_and_only_a_few_tenants_at_a_time()
    {
        var gates = new Gates();
        var items = Enumerable.Range(0, Pass.TenantsAtATime + 2)
            .SelectMany(tenant => new[]
            {
                new Item("any", $"{tenant}-first", Tenant: $"{tenant}"),
                new Item("any", $"{tenant}-second", Tenant: $"{tenant}"),
            })
            .ToArray();

        var pass = RunAsync(items, gates.HandleAsync);
        for (var done = 0; done < items.Length; done++)
        {
            var running = await gates.WaitForAsync(
                Math.Min(Pass.TenantsAtATime, items.Select(item => item.Tenant).Except(gates.Finished()).Count()));
            Assert.InRange(running.Length, 1, Pass.TenantsAtATime);
            Assert.Equal(running.Length, running.Select(item => item.Tenant).Distinct().Count());
            Assert.False(pass.IsCompleted);
            gates.Release(running[0]);
        }

        await pass.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Every_tenant_takes_its_turn_when_too_many_are_slow()
    {
        var tenants = Enumerable.Range(0, 10).Select(index => $"tenant-{index}").ToArray();
        var started = new HashSet<string>(StringComparer.Ordinal);

        // On one thread the first tenant fills the whole pass. New removals of the others cannot extend the wait.
        for (var pass = 0; pass <= tenants.Length; pass++)
            started.UnionWith(
                await FullPassAsync(
                [
                    .. tenants.Select(tenant => new Item("slow", tenant, Tenant: tenant)),
                    .. tenants.Take(5).Select(tenant => new Item("slow", $"{tenant}-removal-{pass}", true, tenant)),
                ]));

        Assert.Subset(started, tenants.Skip(5).ToHashSet());
    }

    [Fact]
    public async Task New_removal_starts_in_the_next_pass_when_slow_tenants_fill_one()
    {
        // The order of new removals of several tenants is random, so repeat until the removal was left out a few times.
        var leftOut = 0;
        for (var round = 0; leftOut < 3; round++)
        {
            var gates = new Gates();
            Item removal = new("any", $"removal-{round}", true, $"other-{round}");
            Item[] items =
            [
                .. Enumerable.Range(0, Pass.TenantsAtATime)
                    .Select(index => new Item("any", $"slow-{round}-{index}", true, $"slow-{round}-{index}")),
                removal,
            ];

            var first = RunAsync(items, gates.HandleAsync);
            var running = await gates.WaitForAsync(Pass.TenantsAtATime);
            _clock.Advance(Pass.TenantStartLimit + Pass.ItemLimit);
            foreach (var item in running)
                gates.Release(item);
            await first.WaitAsync(TimeSpan.FromSeconds(10));
            if (running.Contains(removal))
                continue;
            leftOut++;

            var second = RunAsync(items, gates.HandleAsync);
            running = await gates.WaitForAsync(Pass.TenantsAtATime);
            Assert.Contains(removal, running);
            // The fifth tenant must not start any more, because nobody would release it.
            _clock.Advance(Pass.TargetStartLimit);
            foreach (var item in running)
                gates.Release(item);
            await second.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Item_is_stopped_at_its_limit_and_the_pass_goes_on()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new List<bool>();

        var pass = RunAsync(
            [new("any", "stuck", true), new("any", "other", Tenant: "other")],
            async (item, token) =>
            {
                if (item.Key != "stuck")
                    return;
                var wait = Task.Delay(Timeout.InfiniteTimeSpan, token);
                first.SetResult();
                await wait.ContinueWith(_ => { }, TaskScheduler.Default);
                stopped.Add(token.IsCancellationRequested);
            });

        await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _clock.Advance(Pass.ItemLimit - TimeSpan.FromTicks(1));
        Assert.False(pass.IsCompleted);
        _clock.Advance(TimeSpan.FromTicks(1));
        await pass.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([true], stopped);
    }

    [Fact]
    public async Task Cancelled_pass_waits_for_the_running_items_and_starts_nothing_more()
    {
        var gates = new Gates();
        using var stop = new CancellationTokenSource();
        Item[] items =
        [
            new("any", "a", Tenant: "a"), new("any", "a-next", Tenant: "a"), new("any", "b", Tenant: "b"),
            new("other", "c", Tenant: "c"),
        ];

        var pass = RunAsync(items, gates.HandleAsync, stop.Token);
        var running = await gates.WaitForAsync(3);
        await stop.CancelAsync();
        gates.Release(running[0]);
        gates.Release(running[1]);
        Assert.False(pass.IsCompleted);
        gates.Release(running[2]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(3, gates.Started);
    }

    [Fact]
    public async Task Removal_that_fills_every_pass_takes_its_turn()
    {
        Item[] items = [new("slow", "removal", true), new("slow", "other")];

        Assert.Equal(["removal"], await FullPassAsync(items));
        Assert.Equal(["other"], await FullPassAsync(items));
        Assert.Equal(["removal"], await FullPassAsync(items));
        Assert.Equal(["other"], await FullPassAsync(items));
    }

    [Fact]
    public async Task Every_item_starts_within_as_many_passes_as_its_tenant_has_items()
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
        Assert.Equal(["first"], await FullPassAsync(first, second, Removal(2)));
        Assert.Equal(["second"], await FullPassAsync(first, second, Removal(3)));
        Assert.Equal(["first"], await FullPassAsync(first, second, Removal(4)));
    }

    [Fact]
    public async Task New_removals_that_fill_every_pass_do_not_extend_the_wait_of_an_item_that_never_started()
    {
        Item waiting = new("slow", "waiting");

        Assert.Equal(["removal-1"], await FullPassAsync(waiting, Removal(1)));
        Assert.Equal(["waiting"], await FullPassAsync(waiting, Removal(2)));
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
    public async Task Cancelled_pass_starts_nothing()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(
            [new("any", "a")],
            (_, _) => throw new InvalidOperationException("The pass was cancelled before it started."),
            new CancellationToken(true)));
    }

    private static Item Removal(int number) => new("slow", $"removal-{number}", true);

    /// <summary>Returns what one pass starts when every item takes the whole time.</summary>
    private async Task<IReadOnlyList<string>> FullPassAsync(params Item[] items)
    {
        _started.Clear();
        await RunAsync(items, Pass.TargetStartLimit);
        return [.. _started];
    }

    /// <summary>Records the order when everything runs on one thread and every item takes the same time.</summary>
    private Task RunAsync(Item[] items, TimeSpan duration) => RunAsync(
        items,
        (item, _) =>
        {
            _started.Add(item.Key);
            _clock.Advance(duration);
            return Task.CompletedTask;
        });

    private Task RunAsync(
        Item[] items,
        Func<Item, CancellationToken, Task> handle,
        CancellationToken cancellationToken = default) => _pass.RunAsync(
        items,
        item => item.Target,
        item => item.Tenant,
        item => item.Key,
        item => item.RemovesAccess,
        handle,
        cancellationToken);

    private sealed record Item(
        string Target,
        string Key,
        bool RemovesAccess = false,
        string Tenant = "tenant"
    );

    /// <summary>Holds every item until the test releases it.</summary>
    private sealed class Gates
    {
        private readonly Dictionary<Item, TaskCompletionSource> _running = [];
        private readonly Dictionary<string, int> _finished = new(StringComparer.Ordinal);
        private TaskCompletionSource _changed = New();

        public int Started { get; private set; }

        public async Task HandleAsync(Item item, CancellationToken cancellationToken)
        {
            var gate = New();
            lock (_running)
            {
                _running.Add(item, gate);
                Started++;
                _changed.TrySetResult();
            }

            await gate.Task;
        }

        /// <summary>Waits until that many items run.</summary>
        public async Task<Item[]> WaitForAsync(int count)
        {
            while (true)
            {
                Task changed;
                lock (_running)
                {
                    if (_running.Count >= count)
                        return [.. _running.Keys];
                    _changed = New();
                    changed = _changed.Task;
                }

                await changed.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        /// <summary>The tenants whose two items are done.</summary>
        public string[] Finished()
        {
            lock (_running)
            {
                return [.. _finished.Where(tenant => tenant.Value == 2).Select(tenant => tenant.Key)];
            }
        }

        public void Release(Item item)
        {
            TaskCompletionSource? gate;
            lock (_running)
            {
                _running.Remove(item, out gate);
                _finished[item.Tenant] = _finished.GetValueOrDefault(item.Tenant) + 1;
            }

            gate!.SetResult();
        }

        private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ManualTimer(() => callback(state), GetTimestamp() + dueTime.Ticks);
            lock (_timers)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan time)
        {
            var now = Interlocked.Add(ref _ticks, time.Ticks);
            ManualTimer[] due;
            lock (_timers)
            {
                due = [.. _timers.Where(timer => timer.Due <= now)];
                _timers.RemoveAll(timer => timer.Due <= now);
            }

            foreach (var timer in due)
                timer.Fire();
        }
    }

    private sealed class ManualTimer(
        Action fire,
        long due
    ) : ITimer
    {
        private volatile bool _disposed;

        public long Due => due;

        public void Fire()
        {
            if (!_disposed)
                fire();
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

        public void Dispose() => _disposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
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
