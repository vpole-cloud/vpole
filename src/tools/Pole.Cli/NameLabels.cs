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
        return string.IsNullOrWhiteSpace(name) || !string.Equals(shown, name, StringComparison.Ordinal) || items.Any(other =>
            !ReferenceEquals(other, item) &&
            (string.Equals(getId(other), name, StringComparison.OrdinalIgnoreCase) || string.Equals(
                Appearance(shown),
                Appearance(Shown(other)),
                StringComparison.OrdinalIgnoreCase)));
    }

    private string Shown(T item) => CliConsoleText.SafeValue(getName(item), MaximumLength);

    /// <summary>Differences in spaces and in the encoding of the same character cannot be seen.</summary>
    private static string Appearance(string shown) => string.Join(
        ' ',
        shown.Normalize(NormalizationForm.FormKC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
