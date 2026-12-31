// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Security;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace Pole.Testing;

/// <summary>
/// Keeps one file for each test that has started and not ended, so the evidence of a cancelled job names it. A file holds
/// the class, the method and the start; the values of a theory and the output of a test never get into it.
/// </summary>
public sealed class RunningTestFiles
{
    public const string DirectoryName = "running-tests";
    private readonly string? _directory;
    private readonly ConcurrentDictionary<ITest, string> _files = new(ReferenceEqualityComparer.Instance);

    /// <summary>Without a directory from the gate no files are written.</summary>
    public RunningTestFiles(string? evidenceDirectory = null)
    {
        evidenceDirectory ??= Environment.GetEnvironmentVariable("POLE_TEST_EVIDENCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(evidenceDirectory))
            return;
        try
        {
            _directory = Directory.CreateDirectory(Path.Combine(evidenceDirectory, DirectoryName)).FullName;
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            // Diagnostics must never prevent the tests from running.
        }
    }

    public void Started(ITest test)
    {
        if (_directory is null)
            return;
        var method = test.TestCase.TestMethod;
        var path = Path.Combine(_directory, $"{Guid.NewGuid():N}.json");
        try
        {
            // The export reads the directory while tests run, so it must never see half of a file.
            File.WriteAllText(
                path + ".tmp",
                JsonSerializer.Serialize(
                    new Dictionary<string, object>
                    {
                        ["class"] = method.TestClass.Class.Name,
                        ["method"] = method.Method.Name,
                        ["startedMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    }));
            File.Move(path + ".tmp", path);
            _files[test] = path;
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            // A missing file is a gap in the diagnostics and no failure of the test.
        }
    }

    public void Finished(ITest test)
    {
        if (!_files.TryRemove(test, out var path))
            return;
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            // As above.
        }
    }

    private static bool IsStorageFailure(Exception exception) => exception is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or SecurityException;
}

/// <summary>Passes every message of xUnit on unchanged and records the tests that run.</summary>
public sealed class RunningTestSink(
    IMessageSink next,
    RunningTestFiles files
) : LongLivedMarshalByRefObject, IMessageSink
{
    public bool OnMessage(IMessageSinkMessage message)
    {
        switch (message)
        {
            case ITestStarting starting:
                files.Started(starting.Test);
                break;
            case ITestFinished finished:
                files.Finished(finished.Test);
                break;
        }

        return next.OnMessage(message);
    }
}
