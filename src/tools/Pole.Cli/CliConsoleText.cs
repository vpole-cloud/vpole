// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text;

namespace Pole.Cli;

internal static class CliConsoleText
{
    /// <summary>
    ///     Text from the server or the user, safe to print: control, format, separator and unknown characters
    ///     become a question mark, and a long value is cut.
    /// </summary>
    public static string SafeValue(string? value, int maximumLength = 96)
    {
        if (value is null)
            return "(unknown)";
        var text = new StringBuilder();
        var length = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (length++ == maximumLength)
                return text.Append('…').ToString();
            text.Append(IsPrintable(rune) ? rune.ToString() : "?");
        }

        return text.ToString();
    }

    private static bool IsPrintable(Rune rune) => Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control
        or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
        or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned);
}
