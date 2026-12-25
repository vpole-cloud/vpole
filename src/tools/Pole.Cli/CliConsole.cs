// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Cli;

/// <summary>
///     Where a command reads and writes. Results go to <see cref="Output" />; lists to choose from, questions and
///     failures go to <see cref="Error" />, so a redirected result never hides a question.
/// </summary>
public sealed record CliConsole(
    TextReader Input,
    TextWriter Output,
    TextWriter Error,
    bool CanPrompt
)
{
    public static CliConsole ForProcess() => new(
        Console.In,
        Console.Out,
        Console.Error,
        CanPrompt: !Console.IsInputRedirected && !Console.IsErrorRedirected);
}
