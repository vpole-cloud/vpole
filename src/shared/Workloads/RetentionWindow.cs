// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Workloads;

/// <summary>The time in which a deleted resource can be restored. Its data is erased from the end on.</summary>
public readonly record struct RetentionWindow(
    DateTime StartedAtUtc,
    DateTime EndsAtUtc
)
{
    public static RetentionWindow Start(DateTime nowUtc, TimeSpan retention)
    {
        if (retention < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retention));
        if (nowUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("UTC required.", nameof(nowUtc));
        return new(nowUtc, nowUtc.Add(retention));
    }

    public bool IsOver(DateTime nowUtc) => nowUtc >= EndsAtUtc;

    /// <summary>Ends the time now. An end that has passed stays, so a repeated request moves nothing.</summary>
    public RetentionWindow End(DateTime nowUtc) => IsOver(nowUtc) ? this : this with { EndsAtUtc = nowUtc };
}
