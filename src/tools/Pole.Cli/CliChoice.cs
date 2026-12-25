// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Cli;

/// <summary>Texts around a list. <see cref="Hint" /> is the command that makes the same choice without a terminal.</summary>
internal sealed record ChoiceTexts(
    string Header,
    string Question,
    string HeaderWithoutTerminal,
    string Hint
);

internal static class CliChoice
{
    /// <summary>Asks once in a terminal. Without one it prints the choices and the hint, and never waits for input.</summary>
    public static T? Choose<T>(
        CliConsole console,
        IReadOnlyList<T> items,
        Func<T, string> getLabel,
        ChoiceTexts texts)
        where T : class
    {
        if (!console.CanPrompt)
        {
            console.Error.WriteLine(texts.HeaderWithoutTerminal);
            foreach (var item in items)
                console.Error.WriteLine($"- {getLabel(item)}");
            console.Error.WriteLine(texts.Hint);
            return null;
        }

        console.Error.WriteLine(texts.Header);
        for (var index = 0; index < items.Count; index++)
            console.Error.WriteLine($"{index + 1}. {getLabel(items[index])}");
        console.Error.Write(texts.Question);
        if (int.TryParse(console.Input.ReadLine(), out var choice) && choice >= 1 && choice <= items.Count)
            return items[choice - 1];

        console.Error.WriteLine("Nothing was selected.");
        return null;
    }
}
