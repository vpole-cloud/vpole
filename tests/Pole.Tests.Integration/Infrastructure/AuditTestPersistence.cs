// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Audit.Application;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;

namespace Pole.Tests.Integration.Infrastructure;

internal static class AuditTestPersistence
{
    public static IMongoCollection<TenantAuditRecord> TenantAuditRecords(this IMongoDatabase database) =>
        database.GetCollection<TenantAuditRecord>("TenantAuditRecords");

    public static IMongoCollection<PlatformAuditRecord> PlatformAuditRecords(this IMongoDatabase database) =>
        database.GetCollection<PlatformAuditRecord>("PlatformAuditRecords");

    /// <summary>The production platform audit writer, for persisters a test builds by hand.</summary>
    public static AppendPlatformAuditRecord PlatformAuditWriter(
        this IMongoDatabase database,
        params PlatformAuditActions[] actions)
    {
        var services = new ServiceCollection()
            .AddSingleton(database)
            .AddAuditFeature(new ConfigurationBuilder().Build());
        foreach (var catalog in actions)
            services.AddSingleton(catalog);
        return services.BuildServiceProvider().GetRequiredService<AppendPlatformAuditRecord>();
    }

    /// <summary>Platform records of one action, oldest first.</summary>
    public static Task<List<PlatformAuditRecord>> PlatformAuditRecordsAsync(
        this IMongoDatabase database,
        string actionId) => database.PlatformAuditRecords()
        .Find(record => record.ActionId == actionId)
        .SortBy(record => record.OccurredAtUtc)
        .ThenBy(record => record.Id)
        .ToListAsync();

    /// <summary>Platform records of one action about one subject, oldest first.</summary>
    public static Task<List<PlatformAuditRecord>> PlatformAuditRecordsForAsync(
        this IMongoDatabase database,
        string actionId,
        string subjectId) => database.PlatformAuditRecords()
        .Find(record => record.ActionId == actionId && record.Subjects.Any(subject => subject.Id == subjectId))
        .SortBy(record => record.OccurredAtUtc)
        .ThenBy(record => record.Id)
        .ToListAsync();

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
