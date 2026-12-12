// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Audit.Application.Reads;

/// <summary>Turns validated query-string parameters of the audit reads into a selection and cursor.</summary>
internal static class AuditQueryParameters
{
    public const int DefaultPageSize = 50;
    public const int MaximumPageSize = 200;

    public static bool IsPageSize(int? size) => size is null or >= 1 and <= MaximumPageSize;

    public static bool IsCursor(string? value) => value is null || AuditRecordCursor.TryParse(value, out _);

    public static AuditRecordCursor? Cursor(string? after)
    {
        if (after is null)
            return null;

        return AuditRecordCursor.TryParse(after, out var parsed)
            ? parsed
            : throw new InvalidOperationException("An invalid audit cursor passed request validation.");
    }

    public static HistorySelection History(
        DateTimeOffset? from,
        DateTimeOffset? to,
        AuditActorKind? actorType,
        string? actorId,
        string? subjectType) => new(
        from?.UtcDateTime,
        to?.UtcDateTime,
        actorType is { } kind
            ? new AuditActorFilter(kind, string.IsNullOrWhiteSpace(actorId) ? null : actorId)
            : null,
        string.IsNullOrWhiteSpace(subjectType) ? null : subjectType);
}
