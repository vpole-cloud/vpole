// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Linq.Expressions;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Audit.Application.Reads;

namespace Pole.Features.Audit.Application.Mongo;

internal static class AuditFilters
{
    private static readonly FilterDefinitionBuilder<TenantAuditRecord> Filter = Builders<TenantAuditRecord>.Filter;

    private static readonly RecordFilters<PlatformAuditRecord> PlatformRecords = new(
        record => record.Id,
        record => record.OccurredAtUtc,
        record => record.ExpiresAtUtc,
        record => record.Subjects,
        record => record.Actor);

    private static readonly RecordFilters<TenantAuditRecord> Records = new(
        record => record.Id,
        record => record.OccurredAtUtc,
        record => record.ExpiresAtUtc,
        record => record.Subjects,
        record => record.Actor);

    public static SortDefinition<TenantAuditRecord> NewestFirst => Records.NewestFirst;

    /// <summary>
    ///     Tenant, visibility, expiry, selection and cursor are all applied in the database, so a page never
    ///     carries records the reader may not see and never needs filtering afterwards.
    /// </summary>
    public static FilterDefinition<TenantAuditRecord> Page(AuditRecordPageQuery query, DateTime nowUtc)
    {
        var filters = new List<FilterDefinition<TenantAuditRecord>>
        {
            Filter.Eq(record => record.TenantId, query.Scope.TenantId),
            Records.Unexpired(nowUtc),
        };
        if (!query.IncludeAdministratorRecords)
            filters.Add(Filter.Eq(record => record.Visibility, AuditRecordVisibility.ResourceReaders));

        IEnumerable<FilterDefinition<TenantAuditRecord>> selection = query.Selection switch
        {
            ResourceTimelineSelection resource => [Records.Subject(resource.Type, resource.Id, query.Scope.Groups)],
            HistorySelection history => Records.History(history),
        };
        filters.AddRange(selection);
        if (query.After is { } after)
            filters.Add(Records.After(after));

        return Filter.And(filters);
    }

    public static SortDefinition<PlatformAuditRecord> PlatformNewestFirst => PlatformRecords.NewestFirst;

    /// <summary>Expiry, selection and cursor are applied in the database.</summary>
    public static FilterDefinition<PlatformAuditRecord> PlatformPage(
        PlatformAuditRecordPageQuery query,
        DateTime nowUtc)
    {
        var filters = new List<FilterDefinition<PlatformAuditRecord>> { PlatformRecords.Unexpired(nowUtc) };
        filters.AddRange(PlatformRecords.History(query.Selection));
        if (query.After is { } after)
            filters.Add(PlatformRecords.After(after));

        return Builders<PlatformAuditRecord>.Filter.And(filters);
    }

    /// <summary>Unexpired platform records of signed-in users.</summary>
    public static FilterDefinition<PlatformAuditRecord> PlatformUsers(DateTime nowUtc) =>
        Builders<PlatformAuditRecord>.Filter.And(
            PlatformRecords.Unexpired(nowUtc),
            PlatformRecords.Actor(new AuditActorFilter(AuditActorKind.User, null)));

    /// <summary>
    ///     Criteria shared by tenant and platform records, built from each record type's own fields so both
    ///     collections are queried with the same expiry, history selection, cursor and order.
    /// </summary>
    private sealed class RecordFilters<TRecord>(
        Expression<Func<TRecord, string>> id,
        Expression<Func<TRecord, DateTime>> occurredAtUtc,
        Expression<Func<TRecord, DateTime>> expiresAtUtc,
        Expression<Func<TRecord, IEnumerable<AuditSubjectRecord>>> subjects,
        Expression<Func<TRecord, AuditActorRecord>> actor
    )
    {
        private static readonly FilterDefinitionBuilder<TRecord> Filter = Builders<TRecord>.Filter;

        public SortDefinition<TRecord> NewestFirst { get; } = Builders<TRecord>.Sort
            .Descending(new ExpressionFieldDefinition<TRecord>(occurredAtUtc))
            .Descending(new ExpressionFieldDefinition<TRecord>(id));

        public FilterDefinition<TRecord> Unexpired(DateTime nowUtc) => Filter.Gt(expiresAtUtc, nowUtc);

        /// <summary>Records after the cursor in newest-first order.</summary>
        public FilterDefinition<TRecord> After(AuditRecordCursor after) => Filter.Or(
            Filter.Lt(occurredAtUtc, after.OccurredAtUtc),
            Filter.And(Filter.Eq(occurredAtUtc, after.OccurredAtUtc), Filter.Lt(id, after.Id)));

        /// <summary>
        ///     Type, ID and a visible group must match on the same subject. The group is the one recorded with the
        ///     subject, so a deleted resource keeps its timeline; a subject without a group is visible only to readers
        ///     of every group, and a subject of several groups only to readers of all of them.
        /// </summary>
        public FilterDefinition<TRecord> Subject(
            string type,
            string subjectId,
            ResourceGroupSelection groups)
        {
            var subject = Builders<AuditSubjectRecord>.Filter;
            var filter = subject.Eq(item => item.Type, type) & subject.Eq(item => item.Id, subjectId) &
                subject.InResourceGroups(item => item.ResourceGroupId!, groups);
            // No additional group outside the selection, which a subject without additional groups always satisfies.
            if (groups is SelectedResourceGroups selected)
            {
                var ids = selected.Ids.ToArray();
                filter &= subject.Not(
                    subject.ElemMatch(item => item.AdditionalResourceGroupIds!, group => !ids.Contains(group)));
            }

            return Filter.ElemMatch(subjects, filter);
        }

        public IEnumerable<FilterDefinition<TRecord>> History(HistorySelection history)
        {
            if (history.FromUtc is { } from)
                yield return Filter.Gte(occurredAtUtc, from);
            if (history.ToUtc is { } to)
                yield return Filter.Lt(occurredAtUtc, to);
            if (history.SubjectType is { } subjectType)
                yield return Filter.ElemMatch(subjects, subject => subject.Type == subjectType);
            if (history.Actor is { } actorFilter)
                yield return Actor(actorFilter);
        }

        public FilterDefinition<TRecord> Actor(AuditActorFilter filter) => (filter.Kind, filter.Id) switch
        {
            (AuditActorKind.User, null) => Filter.OfType<AuditActorRecord, UserAuditActorRecord>(actor),
            (AuditActorKind.User, { } userId) => Filter.OfType<AuditActorRecord, UserAuditActorRecord>(
                actor,
                user => user.UserId == userId),
            (AuditActorKind.Credential, null) => Filter.OfType<AuditActorRecord, CredentialAuditActorRecord>(actor),
            (AuditActorKind.Credential, { } credentialId) =>
                Filter.OfType<AuditActorRecord, CredentialAuditActorRecord>(
                    actor,
                    credential => credential.CredentialId == credentialId),
            (AuditActorKind.Automation, null) => Filter.OfType<AuditActorRecord, AutomationAuditActorRecord>(actor),
            (AuditActorKind.Automation, { } sourceId) => Filter.OfType<AuditActorRecord, AutomationAuditActorRecord>(
                actor,
                automation => automation.SourceId == sourceId),
            (AuditActorKind.System, null) => Filter.OfType<AuditActorRecord, SystemAuditActorRecord>(actor),
            (AuditActorKind.System, { } component) => Filter.OfType<AuditActorRecord, SystemAuditActorRecord>(
                actor,
                system => system.Component == component),
            _ => throw new ArgumentOutOfRangeException(nameof(filter), filter.Kind, "Unknown audit actor kind."),
        };
    }
}
