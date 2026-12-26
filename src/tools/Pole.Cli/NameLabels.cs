// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;

namespace Pole.Cli;

/// <summary>
///     Names to show for a list of items. An item gets its ID as well when its name is not enough to recognize or type
///     it: another name looks the same, the name cannot be printed exactly, or it is the ID of another item.
/// </summary>
internal sealed class NameLabels<T>(
    IReadOnlyList<T> items,
    Func<T, string> getName,
    Func<T, string> getId
)
    where T : class
{
    private const int MaximumLength = 200;

    public string Of(T item) => NeedsId(item) ? WithId(item) : Shown(item);

    public string WithId(T item) => $"{Shown(item)} (ID {CliConsoleText.SafeValue(getId(item))})";

    public bool NeedsId(T item)
    {
        var name = getName(item);
        var shown = Shown(item);
        return Appearance(shown).Length == 0 || !string.Equals(shown, name, StringComparison.Ordinal) ||
            items.Any(other =>
                !ReferenceEquals(other, item) &&
                (string.Equals(getId(other), name, StringComparison.OrdinalIgnoreCase) || string.Equals(
                    Appearance(shown),
                    Appearance(Shown(other)),
                    StringComparison.OrdinalIgnoreCase)));
    }

    private string Shown(T item) => CliConsoleText.SafeValue(getName(item), MaximumLength);

    /// <summary>
    ///     What a reader can tell apart. Spaces, characters without a visible shape and different encodings of the same
    ///     character are left out.
    /// </summary>
    private static string Appearance(string shown)
    {
        var visible = new StringBuilder();
        // Normalized before, because that can produce a space, and after, because a removed character can separate a
        // letter from its accent.
        foreach (var rune in shown.Normalize(NormalizationForm.FormKC).EnumerateRunes())
            if (!Rune.IsWhiteSpace(rune) && !IsInvisible(rune.Value))
                visible.Append(rune.ToString());
        return visible.ToString().Normalize(NormalizationForm.FormKC);
    }

    /// <summary>
    ///     Unicode's default-ignorable characters that are letters or marks, and the blank braille pattern.
    ///     <see cref="CliConsoleText.SafeValue" /> replaces the other ones and keeps these, because emoji and some
    ///     scripts need them.
    /// </summary>
    private static bool IsInvisible(int character) => character is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5
        or (>= 0x180B and <= 0x180F) or 0x2800 or 0x3164 or (>= 0xFE00 and <= 0xFE0F) or 0xFFA0
        or (>= 0xE0100 and <= 0xE01EF);
}
