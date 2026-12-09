// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Audit.Application.Reads;

namespace Pole.Features.Audit.Application.Mongo;

internal static class AuditFilters
{
    private static readonly FilterDefinitionBuilder<TenantAuditRecord> Filter = Builders<TenantAuditRecord>.Filter;

    public static SortDefinition<TenantAuditRecord> NewestFirst { get; } = Builders<TenantAuditRecord>.Sort
        .Descending(record => record.OccurredAtUtc)
        .Descending(record => record.Id);

    /// <summary>
    ///     Tenant, visibility, expiry, selection and cursor are all applied in the database, so a page never
    ///     carries records the reader may not see and never needs filtering afterwards.
    /// </summary>
    public static FilterDefinition<TenantAuditRecord> Page(AuditRecordPageQuery query, DateTime nowUtc)
    {
        var filters = new List<FilterDefinition<TenantAuditRecord>>
        {
            Filter.Eq(record => record.TenantId, query.TenantId),
            Filter.Gt(record => record.ExpiresAtUtc, nowUtc),
        };
        if (!query.IncludeAdministratorRecords)
            filters.Add(Filter.Eq(record => record.Visibility, AuditRecordVisibility.ResourceReaders));

        filters.AddRange(Selection(query.Selection));
        if (query.After is { } after)
            filters.Add(
                Filter.Or(
                    Filter.Lt(record => record.OccurredAtUtc, after.OccurredAtUtc),
                    Filter.And(
                        Filter.Eq(record => record.OccurredAtUtc, after.OccurredAtUtc),
                        Filter.Lt(record => record.Id, after.Id))));

        return Filter.And(filters);
    }

    private static IEnumerable<FilterDefinition<TenantAuditRecord>> Selection(AuditRecordSelection selection)
    {
        switch (selection)
        {
            case ResourceTimelineSelection resource:
                // Type and ID must match on the same subject.
                yield return Filter.ElemMatch(
                    record => record.Subjects,
                    subject => subject.Type == resource.Type && subject.Id == resource.Id);
                break;
            case TenantHistorySelection history:
                if (history.FromUtc is { } from)
                    yield return Filter.Gte(record => record.OccurredAtUtc, from);
                if (history.ToUtc is { } to)
                    yield return Filter.Lt(record => record.OccurredAtUtc, to);
                if (history.SubjectType is { } subjectType)
                    yield return Filter.ElemMatch(record => record.Subjects, subject => subject.Type == subjectType);
                if (history.Actor is { } actor)
                    foreach (var filter in Actor(actor))
                        yield return filter;
                break;
        }
    }

    private static IEnumerable<FilterDefinition<TenantAuditRecord>> Actor(AuditActorFilter actor)
    {
        yield return (actor.Kind, actor.Id) switch
        {
            (AuditActorKind.User, null) => Filter.OfType<AuditActorRecord, UserAuditActorRecord>(record => record.Actor),
            (AuditActorKind.User, { } id) => Filter.OfType<AuditActorRecord, UserAuditActorRecord>(
                record => record.Actor,
                user => user.UserId == id),
            (AuditActorKind.Credential, null) =>
                Filter.OfType<AuditActorRecord, CredentialAuditActorRecord>(record => record.Actor),
            (AuditActorKind.Credential, { } id) => Filter.OfType<AuditActorRecord, CredentialAuditActorRecord>(
                record => record.Actor,
                credential => credential.CredentialId == id),
            (AuditActorKind.Automation, null) =>
                Filter.OfType<AuditActorRecord, AutomationAuditActorRecord>(record => record.Actor),
            (AuditActorKind.Automation, { } id) => Filter.OfType<AuditActorRecord, AutomationAuditActorRecord>(
                record => record.Actor,
                automation => automation.SourceId == id),
            (AuditActorKind.System, null) =>
                Filter.OfType<AuditActorRecord, SystemAuditActorRecord>(record => record.Actor),
            (AuditActorKind.System, { } id) => Filter.OfType<AuditActorRecord, SystemAuditActorRecord>(
                record => record.Actor,
                system => system.Component == id),
            _ => throw new ArgumentOutOfRangeException(nameof(actor), actor.Kind, "Unknown audit actor kind."),
        };
    }
}
