// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Audit.Application.Mongo;

namespace Pole.Features.Audit.Application.Reads;

/// <summary>
///     Loads the users with an unexpired platform record, the one with the latest record first. The records are
///     grouped by user before the limit, so a busy user never takes the place of another one. No index serves the
///     grouping; the time limit keeps a very long log from holding the database.
/// </summary>
public sealed class LoadPlatformAuditPeople(
    IMongoCollection<PlatformAuditRecord> records,
    TimeProvider timeProvider
)
{
    public const int MaximumPeople = 200;
    private static readonly TimeSpan QueryTimeLimit = TimeSpan.FromSeconds(5);

    public async Task<PlatformAuditPeople> LoadAsync(CancellationToken ct)
    {
        var people = await records.Aggregate(new AggregateOptions { MaxTime = QueryTimeLimit })
            .Match(AuditFilters.PlatformUsers(timeProvider.GetUtcNow().UtcDateTime))
            .Project(record => new { record.OccurredAtUtc, User = (UserAuditActorRecord)record.Actor })
            .Group(
                record => new { record.User.UserId, record.User.Email },
                group => new
                {
                    group.Key.UserId,
                    group.Key.Email,
                    LatestAtUtc = group.Max(record => record.OccurredAtUtc),
                })
            .Group(
                recorded => recorded.UserId,
                group => new
                {
                    UserId = group.Key,
                    LatestAtUtc = group.Max(recorded => recorded.LatestAtUtc),
                    Emails = group.Select(recorded => new { recorded.Email, recorded.LatestAtUtc }).ToArray(),
                })
            .SortByDescending(person => person.LatestAtUtc)
            .ThenBy(person => person.UserId)
            .Limit(MaximumPeople + 1)
            .ToListAsync(ct);
        return new PlatformAuditPeople(
            people.Take(MaximumPeople)
                .Select(person => new PlatformAuditPersonDto(
                    person.UserId,
                    // A record without an email does not hide the one of an earlier record.
                    person.Emails
                        .Where(recorded => !string.IsNullOrEmpty(recorded.Email))
                        .MaxBy(recorded => recorded.LatestAtUtc)
                        ?.Email))
                .ToArray(),
            people.Count > MaximumPeople);
    }
}
