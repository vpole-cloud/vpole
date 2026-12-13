// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;

namespace Pole.Features.Audit.Application.Records;

/// <summary>Text from a client or an external database, kept only as plain text of a bounded length.</summary>
internal static class AuditClientText
{
    /// <summary>
    ///     The text without control characters and outer spaces, at most <paramref name="maximumLength" /> UTF-16
    ///     units long; empty is none. It is shortened between characters and invalid UTF-16 becomes U+FFFD, so the
    ///     result always encodes as UTF-8 and never fails the write of its record.
    /// </summary>
    public static string? Clean(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var builder = new StringBuilder(Math.Min(value.Length, maximumLength));
        Span<char> units = stackalloc char[2];
        foreach (var rune in value.Trim().EnumerateRunes())
        {
            if (Rune.IsControl(rune))
                continue;
            if (builder.Length + rune.Utf16SequenceLength > maximumLength)
                break;
            builder.Append(units[..rune.EncodeToUtf16(units)]);
        }

        var text = builder.ToString().Trim();
        return text.Length == 0 ? null : text;
    }
}
