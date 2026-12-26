// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Pole.Testing;
using Pole.Tests.E2E.Infrastructure;
using Xunit;

namespace Pole.Tests.E2E;

public sealed class KeycloakStartupTests : IAsyncDisposable
{
    private static readonly DateTime FirstStart = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"pole-keycloak-{Guid.NewGuid():N}");
    private readonly TestPhaseJournal _journal;
    private readonly KeycloakStartup _startup;
    private readonly ManualTime _time = new();

    public KeycloakStartupTests()
    {
        _journal = new TestPhaseJournal("Keycloak startup", _directory);
        _startup = new KeycloakStartup(_journal, _time);
    }

    public async ValueTask DisposeAsync()
    {
        await _startup.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void A_normal_start_records_each_phase_once()
    {
        _startup.ObserveState("Waiting", null, null);
        _startup.ObserveState("", null, null);
        _startup.ObserveState("Starting", null, null);
        _startup.ObserveState("Running", null, FirstStart);
        _startup.ObserveLog("INFO  [org.keycloak.services] (main) KC-SERVICES0032: Import finished successfully");
        _startup.ObserveLog("INFO  [io.quarkus] (main) Keycloak 26.8.2 on JVM started in 10.693s. Listening on: x");
        // Aspire repeats the state when the health changes.
        _startup.ObserveState("Running", null, FirstStart);

        Assert.Equal(
            [
                ("Started", null, null), ("ContainerWaiting", null, null), ("ContainerStarting", null, null),
                ("ContainerStarted", 1, null), ("RealmImported", 1, null), ("ServerListening", 1, null),
            ],
            Records());
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(_startup.StaysStopped);
    }

    [Theory]
    [InlineData("FailedToStart", "ContainerStartFailed", null)]
    [InlineData("Exited", "ContainerExited", 137)]
    [InlineData("Finished", "ContainerExited", 0)]
    public void A_container_that_stays_stopped_ends_the_wait_after_the_allowance(
        string state,
        string phase,
        int? exitCode)
    {
        _startup.ObserveState("Starting", null, null);
        _startup.ObserveState(state, exitCode, null);

        _time.Advance(TimeSpan.FromSeconds(14));
        Assert.False(_startup.StaysStopped);
        // A repeated report of the same state does not start the allowance again.
        _startup.ObserveState(state, exitCode, null);
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.True(_startup.StaysStopped);
        Assert.Equal((phase, null, exitCode), Records()[^1]);
        Assert.Contains($"{phase}, starts=0, exit={exitCode?.ToString() ?? "none"}", _startup.ToString());
    }

    [Theory]
    [InlineData("FailedToStart")]
    [InlineData("Exited")]
    public void A_failure_that_another_start_follows_does_not_end_the_wait(string failure)
    {
        _startup.ObserveState("Running", null, FirstStart);
        _startup.ObserveState(failure, 1, FirstStart);
        _time.Advance(TimeSpan.FromSeconds(10));
        _startup.ObserveState("Starting", null, null);
        _time.Advance(TimeSpan.FromSeconds(60));
        Assert.False(_startup.StaysStopped);

        _startup.ObserveState("Running", null, FirstStart.AddSeconds(70));
        _time.Advance(TimeSpan.FromSeconds(60));

        Assert.False(_startup.StaysStopped);
        Assert.Equal(("ContainerStarted", 2, null), Records()[^1]);
    }

    [Fact]
    public void A_restart_between_two_reports_is_counted()
    {
        _startup.ObserveState("Running", null, FirstStart);
        _startup.ObserveState("Running", null, FirstStart.AddSeconds(30));

        Assert.Equal([("ContainerStarted", 1, null), ("ContainerStarted", 2, null)], Records()[1..]);
    }

    [Fact]
    public void A_start_time_that_arrives_later_is_not_a_restart()
    {
        _startup.ObserveState("Running", null, null);
        _startup.ObserveState("Running", null, FirstStart);
        Assert.Equal(("ContainerStarted", 1, null), Assert.Single(Records()[1..]));

        _startup.ObserveState("Running", null, FirstStart.AddSeconds(30));
        Assert.Equal(("ContainerStarted", 2, null), Records()[^1]);
    }

    [Fact]
    public void An_unknown_state_during_one_start_is_not_a_restart()
    {
        _startup.ObserveState("Running", null, FirstStart);
        _startup.ObserveState("RuntimeUnhealthy", null, FirstStart);
        _startup.ObserveState("Running", null, FirstStart);

        Assert.Equal(("ContainerStarted", 1, null), Records()[^1]);
    }

    [Fact]
    public void Unknown_states_and_log_lines_leave_no_text()
    {
        _startup.ObserveState("canary-state", null, null);
        _startup.ObserveLog("KC_BOOTSTRAP_ADMIN_PASSWORD=canary-password");

        Assert.Equal(("ContainerStateUnknown", null, null), Assert.Single(Records()[1..]));
        Assert.DoesNotContain("canary", File.ReadAllText(_journal.Path) + _startup);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "ResponseReceived", 503)]
    [InlineData(HttpStatusCode.NotFound, "ResponseReceived", 404)]
    [InlineData(null, "RequestFailed", null)]
    public async Task The_wait_ends_with_the_state_of_a_container_that_stays_stopped(
        HttpStatusCode? answer,
        string lastResult,
        int? lastStatus)
    {
        using var activation = _journal.Activate();
        _startup.ObserveState("FailedToStart", null, null);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => WaitAsync(() =>
        {
            _time.Advance(TimeSpan.FromSeconds(20));
            return answer is { } status ? new HttpResponseMessage(status) : throw new HttpRequestException("canary");
        }));

        Assert.Contains("ContainerStartFailed", failure.Message);
        Assert.Equal((lastResult, null, null), Records()[^1]);
        using var last = JsonDocument.Parse(File.ReadAllLines(_journal.Path)[^1]);
        Assert.Equal(lastStatus, Number(last.RootElement.GetProperty("status")));
    }

    [Fact]
    public async Task The_wait_goes_on_when_another_start_follows_a_failure()
    {
        using var activation = _journal.Activate();
        _startup.ObserveState("FailedToStart", null, null);
        var requests = 0;

        await WaitAsync(() =>
        {
            if (++requests > 1)
                return new HttpResponseMessage(HttpStatusCode.OK);
            _startup.ObserveState("Running", null, FirstStart);
            _time.Advance(TimeSpan.FromSeconds(60));
            throw new HttpRequestException("canary");
        });

        Assert.Equal(2, requests);
        Assert.Equal(("DiscoveryAnswered", null, null), Records()[^1]);
    }

    private Task WaitAsync(Func<HttpResponseMessage> respond) => PoleE2EFixture.WaitForKeycloakDiscoveryAsync(
        new Uri("http://localhost"),
        _startup,
        CancellationToken.None,
        new StubHandler(respond));

    private (string Phase, int? Attempt, int? ExitCode)[] Records() =>
    [
        .. File.ReadAllLines(_journal.Path)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Select(record => (record.GetProperty("phase").GetString()!, Number(record.GetProperty("attempt")),
                Number(record.GetProperty("exitCode")))),
    ];

    private static int? Number(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetInt32();

    private sealed class StubHandler(
        Func<HttpResponseMessage> respond
    ) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(respond());
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan time) => _ticks += time.Ticks;
    }
}
