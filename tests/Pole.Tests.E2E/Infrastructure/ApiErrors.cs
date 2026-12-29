// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using Pole.Testing;

namespace Pole.Tests.E2E.Infrastructure;

/// <summary>
/// The errors of the API's log for the message of a failed scenario. The log can contain credentials, tokens and
/// addresses, so only the level, type names and a source location leave this parser, never a message or a line.
/// </summary>
internal static class ApiErrors
{
    private const int MaximumErrors = 8;
    private const int MaximumExceptions = 3;
    private const string None = "none";
    private const string Unlisted = "unlisted";

    // The console formatter indents every line of a message, so an imitated header is no header. The exception is a
    // lone carriage return in a message, which can bring one identifier out as a logger. The export proves it again.
    private static readonly Regex Header = Pattern(
        @"\A(\x1B\[[0-9;]{1,8}m)*(?<level>trce|dbug|info|warn|fail|crit)(\x1B\[[0-9;]{1,8}m)*: (?<category>[^\[\]]{1,512})\[-?[0-9]{1,10}\]\z");

    private static readonly Regex Name = Pattern(@"\A[A-Z][A-Za-z0-9_]{0,127}\z");
    private static readonly Regex ExceptionName = Pattern(@"\b(?<name>[A-Z][A-Za-z0-9]{0,117}Exception)\b");

    private static readonly Regex Frame = Pattern(
        @"\A +at .* in (.*/)?(?<file>src/[A-Za-z0-9_./-]{1,280}\.(cs|fs)):line (?<line>[0-9]{1,7})\z");

    private static readonly Lazy<string> Root = new(RepositoryPaths.FindRoot);

    /// <summary>Adds the failure code and the errors as the last lines, which is where the evidence export looks.</summary>
    internal static string AppendTo(
        string message,
        string? code,
        string errors) => $"{message}\nAPI failure: code={(string.IsNullOrEmpty(code) ? None : Listed(code))}" +
        (errors.Length == 0 ? "" : $"\n{errors}");

    /// <summary>
    /// Describes the last different errors. The log arrives with a delay, so an empty result is read once more.
    /// The budget covers both reads. A failure here must not replace the failure of the scenario.
    /// </summary>
    internal static async Task<string> DescribeAsync(
        Func<IAsyncEnumerable<string>> openLog,
        TimeSpan budget,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(budget);
            await ReadAsync(openLog(), errors, timeout.Token);
            if (errors.Count == 0)
            {
                await Task.Delay(delay, timeout.Token);
                await ReadAsync(openLog(), errors, timeout.Token);
            }
        }
        catch (Exception)
        {
            // The errors read before are still useful.
        }

        return string.Join('\n', errors);
    }

    private static async Task ReadAsync(
        IAsyncEnumerable<string> log,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        Entry? entry = null;
        try
        {
            await foreach (var line in log.WithCancellation(cancellationToken))
            {
                var envelope = LifecycleEvidence.AspireEnvelope.Match(line);
                var text = envelope.Success ? envelope.Groups["message"].Value : line;
                if (text.StartsWith(' '))
                {
                    entry?.Add(text);
                    continue;
                }

                Complete();
                var header = Header.Match(text);
                if (header.Success && header.Groups["level"].Value is "fail" or "crit")
                    entry = new Entry(
                        header.Groups["level"].Value,
                        Listed(header.Groups["category"].Value.Split('.')[^1]));
            }
        }
        finally
        {
            Complete();
        }

        void Complete()
        {
            if (entry?.ToString() is not { } error)
                return;
            entry = null;
            errors.Remove(error);
            errors.Add(error);
            if (errors.Count > MaximumErrors)
                errors.RemoveAt(0);
        }
    }

    private static string Listed(string name) => Name.IsMatch(name) ? name : Unlisted;

    private static bool IsOurs(string file) =>
        !file.Contains("..", StringComparison.Ordinal) && File.Exists(Path.Combine(Root.Value, file));

    private static Regex Pattern(string pattern) => new(
        pattern,
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | RegexOptions.NonBacktracking);

    private sealed class Entry(
        string level,
        string logger
    )
    {
        private readonly List<string> _exceptions = [];
        private string _location = None;

        public void Add(string line)
        {
            if (line.Length > 16_384)
                return;
            // The first frame in our source is the deepest one, because an inner exception is printed first.
            // Libraries also have paths below src/, and a message can imitate a frame, so the file must exist here.
            if (line.TrimStart().StartsWith("at ", StringComparison.Ordinal))
            {
                var frame = Frame.Match(line);
                if (_location == None && frame.Success && IsOurs(frame.Groups["file"].Value))
                    _location = $"{frame.Groups["file"].Value}:{frame.Groups["line"].Value}";
                return;
            }

            foreach (var name in ExceptionName.Matches(line).Select(match => match.Groups["name"].Value))
                if (_exceptions.Count < MaximumExceptions && !_exceptions.Contains(name))
                    _exceptions.Add(name);
        }

        public override string ToString() =>
            $"API error: level={level}, logger={logger}, exceptions={(_exceptions.Count == 0 ? None : string.Join('+', _exceptions))}, at={_location}";
    }
}
