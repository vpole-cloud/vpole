// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pole.Observation;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Tests.Integration.Observation;

/// <summary>Which ends of an observation are normal, and what the log says about the others.</summary>
public sealed class ObservationEndTests
{
    private const string Private = "https://private-host/api/private-namespace";

    [Theory]
    [InlineData("lease lost")]
    [InlineData("source rejected")]
    [InlineData("sample rejected")]
    [InlineData("resource gone")]
    [InlineData("ended during a read")]
    public async Task Normal_end_is_not_logged(string end)
    {
        var session = new Session();
        switch (end)
        {
            case "lease lost":
                session.Renew = _ => Task.FromResult(false);
                break;
            case "source rejected":
                session.SetSource = () => null;
                break;
            case "sample rejected":
                session.Sample = _ => Task.FromResult(ObservationSampleResult.OwnerLost);
                break;
            case "resource gone":
                session.Watch = () => null;
                break;
            case "ended during a read":
                // The read breaks because the observation ends, so its error is no cause.
                session.Sample = async ct =>
                {
                    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    await using var registration = ct.Register(cancelled.SetResult);
                    await cancelled.Task;
                    throw new HttpRequestException(Private);
                };
                session.Renew = _ => Task.FromResult(false);
                break;
        }

        Assert.Empty(await RunAsync(session));
    }

    [Theory]
    [InlineData("read timed out", "Sample: timed out")]
    [InlineData("read refused", "Sample: HttpRequestException 503")]
    [InlineData("read without a result", "Sample: no complete answer")]
    [InlineData("database error", "LeaseRenewal: InvalidOperationException")]
    [InlineData("watch broken", "Watch: InvalidOperationException")]
    public async Task Failure_is_logged_once_with_its_part_and_cause_only(string failure, string cause)
    {
        var session = new Session();
        switch (failure)
        {
            case "read timed out":
                session.Sample = _ => throw new OperationCanceledException(Private);
                break;
            case "read refused":
                session.Sample = _ =>
                    throw new HttpRequestException(Private, null, HttpStatusCode.ServiceUnavailable);
                break;
            case "read without a result":
                session.Sample = _ => Task.FromResult(ObservationSampleResult.Unavailable);
                break;
            case "database error":
                session.Renew = _ => throw new InvalidOperationException(Private);
                break;
            case "watch broken":
                session.Watch = () => throw new InvalidOperationException(Private);
                break;
        }

        Assert.Equal(
            $"Observation owner stopped ({cause}); coverage returns to polling.",
            Assert.Single(await RunAsync(session)));
    }

    /// <summary>Runs one observation in the coordinator until it is released, and returns the warnings.</summary>
    private static async Task<string[]> RunAsync(Session session)
    {
        var clock = new NativeWatchTestClock();
        var log = new Coordinator.Log();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var coordinator = new Coordinator(services.GetRequiredService<IServiceScopeFactory>(), session, clock, log);
        await coordinator.StartAsync(CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!coordinator.Released.IsCompleted)
        {
            await Task.Delay(5, deadline.Token);
            clock.Advance(TimeSpan.FromMilliseconds(500));
        }

        await coordinator.StopAsync(CancellationToken.None);
        return log.Warnings.ToArray();
    }

    private sealed class Session : IObservationSession
    {
        private long version;

        /// <summary>Null ends the watch; an exception breaks it.</summary>
        public Func<ObservationChange?> Watch { get; set; } = () => new ObservationSourceReady("source");

        public Func<long?>? SetSource { get; set; }
        public Func<CancellationToken, Task<bool>> Renew { get; set; } = _ => Task.FromResult(true);

        public Func<CancellationToken, Task<ObservationSampleResult>> Sample { get; set; }
            = _ => Task.FromResult(ObservationSampleResult.Accepted);

        public async IAsyncEnumerable<ObservationChange> WatchAsync([EnumeratorCancellation] CancellationToken ct)
        {
            if (Watch() is not { } change)
                yield break;
            yield return change;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        public Task<long?> SetSourceAsync(
            long expected,
            string? sourceId,
            CancellationToken ct) => Task.FromResult(SetSource is null ? ++version : SetSource());

        public Task<ObservationSampleResult> SampleAsync(ObservationCut cut, CancellationToken ct) => Sample(ct);
        public Task<bool> RenewAsync(CancellationToken ct) => Renew(ct);

        public void RecordSource(bool healthy)
        {
        }

        public void RecordSample(ObservationSampleMetric outcome, TimeSpan elapsed)
        {
        }
    }

    private sealed class Coordinator(
        IServiceScopeFactory scopes,
        Session session,
        TimeProvider clock,
        Coordinator.Log log
    ) : ObservationCoordinator<string, string, string>(
        scopes,
        true,
        1,
        1,
        new ObservationWakeup(),
        clock,
        log)
    {
        private readonly Adapter adapter = new(session, clock);

        public Task Released => adapter.Released.Task;

        protected override IObservationCoordination<string, string, string> CreateAdapter(IServiceProvider provider) =>
            adapter;

        public sealed class Log : ILogger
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

    /// <summary>Gives the session to the coordinator exactly once.</summary>
    private sealed class Adapter(
        Session session,
        TimeProvider clock
    ) : IObservationCoordination<string, string, string>
    {
        private int claimed;
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ReapAsync(int limit, CancellationToken ct) => Task.CompletedTask;

        public Task<ObservationPage<string>> ScanAsync(
            string? cursor,
            int limit,
            CancellationToken ct) => Task.FromResult(new ObservationPage<string>(["key"], null));

        public Task<bool> IsCurrentAsync(
            string key,
            string context,
            string owner,
            CancellationToken ct) => Task.FromResult(true);

        public Task<string?> LoadAsync(string key, CancellationToken ct) => Task.FromResult<string?>("context");

        public bool IsSameContext(string current, string expected) => current == expected;

        public Task<string?> ClaimAsync(
            string context,
            string instanceId,
            CancellationToken ct) => Task.FromResult(Interlocked.Exchange(ref claimed, 1) == 0 ? "owner" : null);

        public Task RunAsync(
            string context,
            string owner,
            CancellationToken ct) => new ObservationOwner(session, clock).RunAsync(0, ct);

        public Task<bool> ReleaseAsync(string owner, CancellationToken ct)
        {
            Released.TrySetResult();
            return Task.FromResult(true);
        }
    }
}
