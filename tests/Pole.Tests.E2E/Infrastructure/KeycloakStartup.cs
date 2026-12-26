// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Aspire.Hosting.ApplicationModel;
using Pole.Testing;

namespace Pole.Tests.E2E.Infrastructure;

/// <summary>
/// Records how the Keycloak container starts. Resource states and logs can contain credentials, so only
/// fixed phases, exit codes and the number of the start leave this class.
/// </summary>
internal sealed class KeycloakStartup(
    TestPhaseJournal? journal,
    TimeProvider? timeProvider = null
) : IAsyncDisposable
{
    public const string ResourceName = "pole-keycloak";

    // Aspire repeats a failed start by itself, so one failure does not mean that Keycloak will not come.
    private static readonly TimeSpan RestartAllowance = TimeSpan.FromSeconds(15);

    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly List<Task> _watchers = [];
    private int _attempt;
    private int? _exitCode;
    private bool _imported;
    private bool _listening;
    private TestPhase? _phase;
    private DateTime? _started;
    private long _stoppedAt;

    /// <summary>Whether the container stopped, or never started, and Aspire did not start it again.</summary>
    public bool StaysStopped
    {
        get
        {
            lock (_lock)
                return IsStopped(_phase) && _time.GetElapsedTime(_stoppedAt) >= RestartAllowance;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        Task[] watchers;
        lock (_lock)
            watchers = [.. _watchers];
        await Task.WhenAll(watchers);
        _shutdown.Dispose();
    }

    public void Watch(ResourceNotificationService notifications, ResourceLoggerService logs) =>
        Start(() => WatchStatesAsync(notifications, logs));

    public void ObserveState(
        string? state,
        int? exitCode,
        DateTime? started)
    {
        // Aspire reports an empty state while it creates the container.
        if (string.IsNullOrEmpty(state))
            return;
        var phase = state switch
        {
            "NotStarted" or "Waiting" => TestPhase.ContainerWaiting,
            "Starting" => TestPhase.ContainerStarting,
            "Running" => TestPhase.ContainerStarted,
            "FailedToStart" => TestPhase.ContainerStartFailed,
            "Exited" or "Finished" or "Terminated" => TestPhase.ContainerExited,
            _ => TestPhase.ContainerStateUnknown,
        };
        lock (_lock)
        {
            // Every other change of the resource, such as its health, repeats the state.
            var restarted = _started is not null && started is not null && started != _started;
            if (phase == _phase && !(phase == TestPhase.ContainerStarted && restarted))
            {
                _started ??= started;
                return;
            }

            // After an unknown state the same start can be reported again.
            if (phase == TestPhase.ContainerStarted && (started is null || started != _started))
            {
                _attempt++;
                _started = started;
                _imported = _listening = false;
            }

            if (IsStopped(phase))
                _stoppedAt = _time.GetTimestamp();
            _phase = phase;
            _exitCode = IsStopped(phase) ? exitCode : null;
            journal?.Record(phase, attempt: _attempt == 0 ? null : _attempt, exitCode: _exitCode);
        }
    }

    public void ObserveLog(string line)
    {
        lock (_lock)
        {
            if (!_imported && line.Contains("KC-SERVICES0032", StringComparison.Ordinal))
            {
                _imported = true;
                journal?.Record(TestPhase.RealmImported, attempt: _attempt);
            }
            else if (!_listening && line.Contains("[io.quarkus]", StringComparison.Ordinal) &&
                     line.Contains(" started in ", StringComparison.Ordinal))
            {
                _listening = true;
                journal?.Record(TestPhase.ServerListening, attempt: _attempt);
            }
        }
    }

    public override string ToString()
    {
        lock (_lock)
            return $"Keycloak container: {_phase?.ToString() ?? "no state"}, starts={_attempt}, " +
                $"exit={_exitCode?.ToString() ?? "none"}, realmImported={_imported}, listening={_listening}.";
    }

    private static bool IsStopped(TestPhase? phase) =>
        phase is TestPhase.ContainerStartFailed or TestPhase.ContainerExited;

    private async Task WatchStatesAsync(ResourceNotificationService notifications, ResourceLoggerService logs)
    {
        string? logged = null;
        await foreach (var change in notifications.WatchAsync(_shutdown.Token))
        {
            if (change.Resource.Name != ResourceName)
                continue;
            ObserveState(change.Snapshot.State?.Text, change.Snapshot.ExitCode, change.Snapshot.StartTimeStamp);
            // The log exists only after the container has started. A new container has a new ID.
            if (change.Snapshot.State?.Text != "Running" || change.ResourceId == logged)
                continue;
            logged = change.ResourceId;
            Start(() => WatchLogAsync(logs, change.ResourceId));
        }
    }

    private async Task WatchLogAsync(ResourceLoggerService logs, string resourceId)
    {
        await foreach (var batch in logs.WatchAsync(resourceId).WithCancellation(_shutdown.Token))
        foreach (var line in batch)
            ObserveLog(line.Content);
    }

    private void Start(Func<Task> watch)
    {
        var watcher = IgnoreFailureAsync(watch);
        lock (_lock)
            _watchers.Add(watcher);
    }

    private static async Task IgnoreFailureAsync(Func<Task> watch)
    {
        try
        {
            await watch();
        }
        catch (Exception)
        {
            // Missing evidence must neither fail a start that works nor replace the error of one that does not.
        }
    }
}
