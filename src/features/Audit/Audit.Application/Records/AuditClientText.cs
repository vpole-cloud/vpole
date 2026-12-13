// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Audit.Application.Records;

/// <summary>Text from a client or an external database, kept only as plain text of a bounded length.</summary>
internal static class AuditClientText
{
    /// <summary>The text without control characters and outer spaces, shortened to its limit; empty is none.</summary>
    public static string? Clean(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = new string(value.Where(character => !char.IsControl(character)).ToArray()).Trim();
        if (text.Length == 0)
            return null;
        return text.Length <= maximumLength ? text : text[..maximumLength];
    }
}
