// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Pole.Testing;

public enum TestPhase
{
    Started, Discovery, Selection, Action, RequestStarted, ResponseReceived,
    RequestCancelled, RequestFailed, SnapshotAccepted, StreamOpening, StreamReading,
    StreamEnded, StreamFailed, Cleanup, Completed, Failed, Truncated, BodyCompleted,
    ProblemReceived, ContainerPortTaken, ContainerStarted,
    ContainerWaiting, ContainerStarting, ContainerStartFailed, ContainerExited, ContainerStateUnknown,
    ContainerAttemptFailed,
    RealmImported, ServerListening, DiscoveryAnswered,
}

/// <summary>Bounded diagnostic metadata. Caller-owned identifiers are hashed; payloads are never accepted.</summary>
public sealed class TestPhaseJournal
{
    private static readonly AsyncLocal<TestPhaseJournal?> Ambient = new();
    private const int MaximumRecords = 1024;
    private const int FirstRecords = 512;
    private const int LastRecords = 256;
    private readonly List<string> _lines = [];
    private readonly Lock _lock = new();
    private readonly string _scenario;
    private readonly long _started = Stopwatch.GetTimestamp();
    private long _nextRequest;
    private long _omitted;
    private bool _unavailable;

    public TestPhaseJournal(string scenario, string? directory = null)
    {
        _scenario = Hash(scenario)!;
        try
        {
            directory ??= Environment.GetEnvironmentVariable("POLE_TEST_EVIDENCE_DIRECTORY") ??
                System.IO.Path.GetFullPath(System.IO.Path.Combine(".artifacts", "test-phases"));
            Directory.CreateDirectory(directory);
            Path = System.IO.Path.Combine(directory, $"{_scenario}-{Guid.NewGuid():N}.jsonl");
            Record(TestPhase.Started);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException or SecurityException)
        {
            // Diagnostics must never prevent the scenario from starting or hide its actual failure.
            _unavailable = true;
        }
    }

    public string Path { get; } = "";
    public static TestPhaseJournal? Current => Ambient.Value;

    public long AllocateRequestId() => Interlocked.Increment(ref _nextRequest);

    public IDisposable Activate()
    {
        var previous = Ambient.Value;
        Ambient.Value = this;
        return new Activation(previous);
    }

    public bool Record(
        TestPhase phase,
        string? resourceId = null,
        string? instanceUid = null,
        string? container = null,
        long? request = null,
        int? status = null,
        long? revision = null,
        long? generation = null,
        long? observationVersion = null,
        string? code = null,
        int? attempt = null,
        int? exitCode = null,
        string? step = null,
        string? cause = null)
    {
        lock (_lock)
        {
            if (_unavailable || !Enum.IsDefined(phase))
                return false;
            var line = JsonSerializer.Serialize(
                new
                {
                    scenario = _scenario,
                    elapsedMs = (long)Stopwatch.GetElapsedTime(_started).TotalMilliseconds,
                    phase = phase.ToString(),
                    resource = Hash(resourceId),
                    instance = Hash(instanceUid),
                    container = Hash(container),
                    request,
                    status,
                    revision,
                    generation,
                    observationVersion,
                    code,
                    attempt,
                    exitCode,
                    step,
                    cause,
                });
            try
            {
                if (_lines.Count == MaximumRecords)
                    OmitMiddle();
                File.AppendAllText(Path, line + Environment.NewLine);
                _lines.Add(line);
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Evidence failures must not replace an exception already leaving the scenario.
                _unavailable = true;
                return false;
            }
        }
    }

    /// <summary>A failure shows at the end of a long scenario, so its middle is dropped instead.</summary>
    private void OmitMiddle()
    {
        var removed = MaximumRecords - FirstRecords - LastRecords;
        _lines.RemoveRange(FirstRecords, removed);
        // An earlier gap record is always the first removed line; it is not an omitted event.
        _omitted += _omitted == 0 ? removed : removed - 1;
        _lines.Insert(
            FirstRecords,
            JsonSerializer.Serialize(
                new { scenario = _scenario, phase = nameof(TestPhase.Truncated), omitted = _omitted }));
        // An interrupted rewrite must leave the previous journal intact.
        var replacement = Path + ".tmp";
        File.WriteAllLines(replacement, _lines);
        File.Move(replacement, Path, overwrite: true);
    }

    private static string? Hash(string? value) =>
        value is null ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class Activation(
        TestPhaseJournal? previous
    ) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            Ambient.Value = previous;
        }
    }
}
