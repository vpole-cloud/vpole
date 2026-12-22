// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Telemetry.Domain;

public sealed record TelemetryTimestamps(
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc
)
{
    public static TelemetryTimestamps CreatedAt(DateTime createdAtUtc) => createdAtUtc.Kind == DateTimeKind.Utc
        ? new TelemetryTimestamps(createdAtUtc, createdAtUtc)
        : throw new ArgumentException("Creation time must be UTC.", nameof(createdAtUtc));

    public TelemetryTimestamps ChangedAt(DateTime changedAtUtc) =>
        changedAtUtc.Kind == DateTimeKind.Utc && changedAtUtc >= CreatedAtUtc
            ? this with { UpdatedAtUtc = changedAtUtc }
            : throw new ArgumentException("Change time must be UTC and follow creation.", nameof(changedAtUtc));
}
