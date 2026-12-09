// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Audit.Application.Mongo;

namespace Pole.Features.Audit.Application.Reads;

public sealed record AuditRecordPageResult(
    IReadOnlyList<TenantAuditRecord> Items,
    string? NextCursor
);

/// <summary>Loads one page newest first. Records past expiry are excluded before the TTL job removes them.</summary>
public sealed class LoadAuditRecordPage(
    IMongoCollection<TenantAuditRecord> records,
    TimeProvider timeProvider
)
{
    public async Task<AuditRecordPageResult> LoadAsync(AuditRecordPageQuery query, CancellationToken ct)
    {
        var page = await records
            .Find(AuditFilters.Page(query, timeProvider.GetUtcNow().UtcDateTime))
            .Sort(AuditFilters.NewestFirst)
            .Limit(query.PageSize + 1)
            .ToListAsync(ct);
        var items = page.Take(query.PageSize).ToArray();
        var next = page.Count > query.PageSize
            ? new AuditRecordCursor(items[^1].OccurredAtUtc, items[^1].Id).Encode()
            : null;
        return new AuditRecordPageResult(items, next);
    }
}
