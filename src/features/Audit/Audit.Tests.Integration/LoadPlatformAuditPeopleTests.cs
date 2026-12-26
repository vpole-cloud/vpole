// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using Pole.Features.Audit.Application.Reads;
using Pole.Features.Audit.Domain;
using Xunit;

namespace Pole.Features.Audit.Tests.Integration;

[Collection(nameof(AuditMongoCollection))]
public sealed class LoadPlatformAuditPeopleTests(
    AuditMongoFixture fixture
) : IAsyncLifetime
{
    private static readonly DateTime Now = DateTime.UtcNow;

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Each_user_appears_once_in_the_order_of_their_latest_record_with_their_latest_email()
    {
        await fixture.PlatformRecords.InsertManyAsync(
        [
            Record(1, new UserAuditActorRecord("ada", null)),
            Record(2, new UserAuditActorRecord("grace", "grace@example.test")),
            Record(3, new UserAuditActorRecord("ada", "ada@new.example.test")),
            Record(4, new UserAuditActorRecord("ada", "zoe@old.example.test")),
            Record(5, new UserAuditActorRecord("unnamed", null)),
        ]);

        var people = await LoadAsync();

        Assert.Equal(
            [
                new PlatformAuditPersonDto("ada", "ada@new.example.test"),
                new PlatformAuditPersonDto("grace", "grace@example.test"),
                new PlatformAuditPersonDto("unnamed", null),
            ],
            people.Items);
        Assert.False(people.IsTruncated);
    }

    [Fact]
    public async Task Expired_records_and_other_actors_name_nobody()
    {
        await fixture.PlatformRecords.InsertManyAsync(
        [
            Record(1, new SystemAuditActorRecord("pole/tenants")),
            Record(2, new UserAuditActorRecord("gone", "gone@example.test")) with
            {
                ExpiresAtUtc = Now.AddMinutes(-1),
            },
        ]);

        var people = await LoadAsync();

        Assert.Empty(people.Items);
        Assert.False(people.IsTruncated);
    }

    [Fact]
    public async Task The_limit_counts_people_and_not_records()
    {
        var busy = Enumerable.Range(0, LoadPlatformAuditPeople.MaximumPeople)
            .Select(_ => Record(1, new UserAuditActorRecord("busy", null)));
        var others = Enumerable.Range(1, LoadPlatformAuditPeople.MaximumPeople - 1)
            .Select(index => Record(1 + index, new UserAuditActorRecord($"user-{index}", null)));
        await fixture.PlatformRecords.InsertManyAsync([.. busy, .. others]);

        var all = await LoadAsync();
        await fixture.PlatformRecords.InsertOneAsync(Record(500, new UserAuditActorRecord("oldest", null)));
        var cut = await LoadAsync();

        Assert.Equal(LoadPlatformAuditPeople.MaximumPeople, all.Items.Length);
        Assert.False(all.IsTruncated);
        Assert.Equal(all.Items, cut.Items);
        Assert.True(cut.IsTruncated);
    }

    private async Task<PlatformAuditPeople> LoadAsync()
    {
        await using var services = fixture.CreateServices();
        return await services.GetRequiredService<LoadPlatformAuditPeople>().LoadAsync(CancellationToken.None);
    }

    private static PlatformAuditRecord Record(int minutesAgo, AuditActorRecord actor) => new(
        ObjectId.GenerateNewId().ToString(),
        AuditMongoFixture.PlatformActionId,
        Now.AddMinutes(-minutesAgo),
        Now.AddDays(30),
        "trace",
        "correlation",
        [new AuditSubjectRecord("pole/test-target", "507f1f77bcf86cd799439014", "lab", null, null)],
        actor,
        ImmutableList<AuditChangeRecord>.Empty,
        null);
}
