// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Audit.Domain;

namespace Pole.Tests.Integration.Infrastructure;

internal static class AuditTestPersistence
{
    public static IMongoCollection<TenantAuditRecord> TenantAuditRecords(this IMongoDatabase database) =>
        database.GetCollection<TenantAuditRecord>("TenantAuditRecords");

    /// <summary>Records whose primary or secondary subject is the resource, oldest first.</summary>
    public static Task<List<TenantAuditRecord>> AuditRecordsForAsync(
        this IMongoDatabase database,
        string tenantId,
        string subjectId) => database.TenantAuditRecords()
        .Find(record => record.TenantId == tenantId && record.Subjects.Any(subject => subject.Id == subjectId))
        .SortBy(record => record.OccurredAtUtc)
        .ThenBy(record => record.Id)
        .ToListAsync();
}
