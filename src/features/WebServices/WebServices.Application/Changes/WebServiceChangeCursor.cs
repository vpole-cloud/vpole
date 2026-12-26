// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text;
using MongoDB.Bson;
using Pole.Features.SourceBuilds.Contracts;

namespace Pole.Features.WebServices.Application.Changes;

/// <summary>
///     Where the next page continues. Releases and builds are two histories, so each has a position of its own. A
///     missing position means that no page has reached that history yet.
/// </summary>
public readonly record struct WebServiceChangeCursor(
    long? ReleaseRevision,
    SourceBuildPosition? Build
)
{
    public string Encode() => Convert.ToBase64String(
        Encoding.UTF8.GetBytes(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{ReleaseRevision ?? 0:x}:{Build?.CreatedAtUtc.Ticks ?? 0:x}:{Build?.Id}")));

    public static bool TryParse(string? value, out WebServiceChangeCursor cursor)
    {
        cursor = default;
        if (value is null || value.Length > 128)
            return false;
        Span<byte> bytes = stackalloc byte[96];
        if (!Convert.TryFromBase64String(value, bytes, out var length))
            return false;
        var parts = Encoding.UTF8.GetString(bytes[..length]).Split(':');
        if (parts.Length != 3 || !TryParseHex(parts[0], out var revision) || !TryParseHex(parts[1], out var ticks))
            return false;

        SourceBuildPosition? build = null;
        if (parts[2].Length > 0)
        {
            if (!ObjectId.TryParse(parts[2], out _) || ticks > DateTime.MaxValue.Ticks ||
                ticks % TimeSpan.TicksPerMillisecond != 0)
                return false;
            build = new SourceBuildPosition(new DateTime(ticks, DateTimeKind.Utc), parts[2]);
        }
        else if (ticks != 0)
            return false;

        if (revision == 0 && build is null)
            return false;
        cursor = new WebServiceChangeCursor(revision == 0 ? null : revision, build);
        return true;
    }

    private static bool TryParseHex(string value, out long number) => long.TryParse(
        value,
        NumberStyles.AllowHexSpecifier,
        CultureInfo.InvariantCulture,
        out number) && number >= 0;
}
