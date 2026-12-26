// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pole.Observation;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Tests.Integration.Observation;

/// <summary>When an observation that ended may start again. The clock moves only when a test moves it.</summary>
public sealed class ObservationRestartTests
{
    private static readonly TimeSpan AlmostRestart = ObservationPolicy.RestartInterval - TimeSpan.FromMilliseconds(1);

    [Theory]
    [InlineData("source ends", 0)]
    [InlineData("source fails", 1)]
    [InlineData("read fails", 1)]
    [InlineData("release fails", 1)]
    public async Task An_observation_that_ends_by_itself_starts_again_after_the_interval(string end, int warnings)
    {
        var world = new World { End = _ => end };
        await using var server = await world.StartServerAsync();
        await server.EndedAsync(1);
        await server.ScanAsync(5);
        Assert.Equal(["key 1"], world.Claims);
        Assert.Equal(warnings, server.Warnings.Count);

        var ran = world.Clock.GetUtcNow() - world.LastClaim;
        world.Clock.Advance(AlmostRestart - ran);
        await server.ScanAsync(2);
        Assert.Equal(["key 1"], world.Claims);

        world.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await server.EndedAsync(2);
        await server.ScanAsync(2);
        Assert.Equal(["key 1", "key 1"], world.Claims);
        Assert.Equal(2 * warnings, server.Warnings.Count);
    }

    [Fact]
    public async Task Every_change_of_the_context_starts_it_again_at_once()
    {
        var world = new World { End = context => context == 3 ? "stays" : "source ends" };
        await using var server = await world.StartServerAsync();
        await server.EndedAsync(1);
        world.Context = 2;
        await server.EndedAsync(2);
        world.Context = 3;
        await server.ClaimedAsync(3);
        await server.ScanAsync(2);
        Assert.Equal(["key 1", "key 2", "key 3"], world.Claims);
        Assert.Equal(0, server.Waiting);
    }

    [Fact]
    public async Task It_starts_again_at_once_when_its_context_was_gone_for_a_moment()
    {
        var world = new World { End = _ => "source ends" };
        await using var server = await world.StartServerAsync();
        await server.WaitingAsync(1);
        world.Context = null;
        await server.ScanAsync(1);
        world.Context = 1;
        await server.EndedAsync(2);
    }

    [Fact]
    public async Task It_starts_again_at_once_when_it_ended_because_its_lease_was_gone()
    {
        // For example after a reload of the page: the interest was removed, and a new one arrived.
        var world = new World { End = _ => "source ends", LeaseKept = false };
        await using var server = await world.StartServerAsync();
        await server.EndedAsync(3);
        Assert.Equal(0, server.Waiting);
    }

    [Fact]
    public async Task It_starts_again_at_once_after_it_ran_longer_than_the_interval()
    {
        var world = new World { End = _ => "on request" };
        await using var server = await world.StartServerAsync();
        await server.ScanAsync(1);
        world.Clock.Advance(ObservationPolicy.RestartInterval);
        world.EndNow();
        await server.ClaimedAsync(2);
        await server.ScanAsync(2);
        Assert.Equal(["key 1", "key 1"], world.Claims);
    }

    [Fact]
    public async Task A_waiting_observation_takes_no_place_and_does_not_hold_back_the_others()
    {
        var world = new World { Keys = ["ends", "stays"], End = _ => "by key" };
        await using var server = await world.StartServerAsync(maximumSources: 1);
        await server.ClaimedAsync(2);
        await server.ScanAsync(3);
        Assert.Equal(["ends 1", "stays 1"], world.Claims);
        Assert.Equal(1, server.Waiting);
    }

    [Fact]
    public async Task Nothing_is_remembered_after_the_interval_when_nobody_looks_any_more()
    {
        var world = new World { Keys = ["a", "b", "c"], End = _ => "source ends" };
        await using var server = await world.StartServerAsync();
        await server.WaitingAsync(3);
        world.Keys = [];
        world.Clock.Advance(ObservationPolicy.RestartInterval);
        await server.ScanAsync(1);
        Assert.Equal(0, server.Waiting);
        Assert.Equal(3, world.Claims.Count);
    }

    [Fact]
    public async Task Each_server_makes_one_attempt_per_interval()
    {
        var world = new World { End = _ => "source ends" };
        await using var first = await world.StartServerAsync();
        await first.EndedAsync(1);
        await using var second = await world.StartServerAsync();
        await second.EndedAsync(1);
        await first.ScanAsync(3);
        await second.ScanAsync(3);
        Assert.Equal(2, world.Claims.Count);
    }

    /// <summary>What all servers share: the interests, the context and the clock.</summary>
    private sealed class World
    {
        private readonly TaskCompletionSource ending = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public NativeWatchTestClock Clock { get; } = new();
        public string[] Keys { get; set; } = ["key"];
        public int? Context { get; set; } = 1;
        public required Func<int, string> End { get; init; }
        public bool LeaseKept { get; init; } = true;
        public ConcurrentQueue<string> Claims { get; } = new();
        public DateTimeOffset LastClaim { get; set; }
        public bool ReadIsDue { get; set; }
        public Task Ending => ending.Task;
        public void EndNow() => ending.TrySetResult();

        public async Task<Server> StartServerAsync(int maximumSources = 8)
        {
            var server = new Server(this, maximumSources);
            await server.StartAsync(CancellationToken.None);
            return server;
        }
    }

    private sealed class Server : ObservationCoordinator<string, Context, string>, IAsyncDisposable
    {
        private readonly Adapter adapter;
        private readonly Log log;
        private readonly ServiceProvider services;
        private readonly ObservationWakeup wakeup;
        private readonly World world;

        public Server(World world, int maximumSources) : this(
            world,
            maximumSources,
            new ServiceCollection().BuildServiceProvider(),
            new ObservationWakeup(),
            new Log())
        {
        }

        private Server(
            World world,
            int maximumSources,
            ServiceProvider services,
            ObservationWakeup wakeup,
            Log log) : base(
            services.GetRequiredService<IServiceScopeFactory>(),
            true,
            maximumSources,
            8,
            wakeup,
            world.Clock,
            log)
        {
            this.world = world;
            this.services = services;
            this.wakeup = wakeup;
            this.log = log;
            adapter = new Adapter(world);
        }

        public int Waiting => WaitingCount;
        public ConcurrentQueue<string> Warnings => log.Warnings;

        public async ValueTask DisposeAsync()
        {
            await StopAsync(CancellationToken.None);
            Dispose();
            await services.DisposeAsync();
        }

        /// <summary>Waits until so many observations have ended. Only the short delay before a read needs the clock.</summary>
        public Task EndedAsync(int count) => UntilAsync(
            () => adapter.Released >= count,
            () =>
            {
                wakeup.Notify();
                if (world.ReadIsDue)
                    world.Clock.Advance(TimeSpan.FromMilliseconds(10));
            });

        public Task ClaimedAsync(int count) => UntilAsync(() => world.Claims.Count >= count, wakeup.Notify);
        public Task WaitingAsync(int count) => UntilAsync(() => WaitingCount == count, wakeup.Notify);

        /// <summary>Runs whole scans without moving the clock. The first may already have begun before the call.</summary>
        public async Task ScanAsync(int count)
        {
            for (var index = 0; index <= count; index++)
            {
                var seen = adapter.Scans;
                await UntilAsync(() => adapter.Scans > seen, wakeup.Notify);
            }
        }

        protected override IObservationCoordination<string, Context, string> CreateAdapter(IServiceProvider provider) =>
            adapter;

        private static async Task UntilAsync(Func<bool> reached, Action step)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!reached())
            {
                step();
                await Task.Delay(1, deadline.Token);
            }
        }
    }

    private sealed record Context(
        string Key,
        int Version
    );

    private sealed class Adapter(
        World world
    ) : IObservationCoordination<string, Context, string>
    {
        private int released;
        private int scans;
        public int Released => Volatile.Read(ref released);
        public int Scans => Volatile.Read(ref scans);

        public Task ReapAsync(int limit, CancellationToken ct) => Task.CompletedTask;

        public Task<ObservationPage<string>> ScanAsync(
            string? cursor,
            int limit,
            CancellationToken ct)
        {
            Interlocked.Increment(ref scans);
            return Task.FromResult(new ObservationPage<string>(world.Keys, null));
        }

        public Task<bool> IsCurrentAsync(
            string key,
            Context context,
            string owner,
            CancellationToken ct) => Task.FromResult(true);

        public Task<Context?> LoadAsync(string key, CancellationToken ct) =>
            Task.FromResult(world.Context is { } version ? new Context(key, version) : null);

        public bool IsSameContext(Context current, Context expected) => current == expected;

        public Task<string?> ClaimAsync(
            Context context,
            string instanceId,
            CancellationToken ct)
        {
            world.Claims.Enqueue($"{context.Key} {context.Version}");
            world.LastClaim = world.Clock.GetUtcNow();
            return Task.FromResult<string?>("owner");
        }

        public Task RunAsync(
            Context context,
            string owner,
            CancellationToken ct) => new ObservationOwner(new Session(world, context), world.Clock).RunAsync(0, ct);

        public Task<bool> ReleaseAsync(string owner, CancellationToken ct)
        {
            Interlocked.Increment(ref released);
            return world.End(0) == "release fails"
                ? throw new InvalidOperationException()
                : Task.FromResult(world.LeaseKept);
        }
    }

    private sealed class Session(
        World world,
        Context context
    ) : IObservationSession
    {
        private long version;

        public async IAsyncEnumerable<ObservationChange> WatchAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            switch (world.End(context.Version))
            {
                case "source ends" or "release fails":
                case "by key" when context.Key == "ends":
                    yield break;
                case "source fails":
                    throw new InvalidOperationException();
                case "on request":
                    await world.Ending.WaitAsync(ct);
                    yield break;
            }

            yield return new ObservationSourceReady("source");
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        public Task<long?> SetSourceAsync(
            long expected,
            string? sourceId,
            CancellationToken ct)
        {
            world.ReadIsDue = sourceId is not null;
            return Task.FromResult<long?>(++version);
        }

        public Task<ObservationSampleResult> SampleAsync(ObservationCut cut, CancellationToken ct)
        {
            world.ReadIsDue = false;
            return world.End(context.Version) == "read fails"
                ? throw new HttpRequestException()
                : Task.FromResult(ObservationSampleResult.Accepted);
        }

        public Task<bool> RenewAsync(CancellationToken ct) => Task.FromResult(true);

        public void RecordSource(bool healthy)
        {
        }

        public void RecordSample(ObservationSampleMetric outcome, TimeSpan elapsed)
        {
        }
    }

    private sealed class Log : ILogger
    {
        public ConcurrentQueue<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                Warnings.Enqueue(formatter(state, exception));
        }
    }
}
