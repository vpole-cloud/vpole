// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Outbox.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Domain;
using Pole.Features.RedisServices.Tests.Integration.Infrastructure;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Xunit;

namespace Pole.Features.RedisServices.Tests.Integration.RedisServices;

/// <summary>
///     The reconciler advances a deployment's revision on its own. A command must not fail because that happened
///     between its read of the placement and its transaction.
/// </summary>
public sealed class RedisDeploymentRevisionRaceTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const int MaxAttempts = 3;
    private Func<int, Task>? _afterRead;
    private int _reads;

    protected override void ConfigureServices(IServiceCollection services)
    {
        var load = services.Last(item => item.ServiceType == typeof(LoadResourceDeploymentPlanningSnapshot))
            .ImplementationFactory!;
        services.AddScoped<LoadResourceDeploymentPlanningSnapshot>(provider => async (
            request, session,
            ct) =>
        {
            var read = await ((LoadResourceDeploymentPlanningSnapshot)load(provider))(request, session, ct);
            if (_afterRead is { } interrupt)
                await interrupt(++_reads);
            return read;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_accepts_a_revision_advanced_after_its_read(bool conditional)
    {
        var id = await SeedAsync();
        var larger = await SeedLargerComputeProfileAsync();
        var before = await ReadWritesAsync();
        _afterRead = read => read == 1 ? AdvanceRevisionAsync() : Task.CompletedTask;

        (await Mediator.Send(
            RedisTestData.ConfigureRedis(tags: "mine") with
            {
                ComputeProfile = larger,
                ExpectedVersions = conditional ? [new ResourceVersion(id, before.Revision)] : null,
            })).AssertSuccess();

        Assert.Equal(2, _reads);
        Assert.Equal(
            new Writes(before.Revision + 1, before.Events + 1, before.AuditRecords + 1, CpuMillis: 500 + 10),
            await ReadWritesAsync());
        // The first attempt gives its quota back; only the creation and the second attempt use theirs.
        await AssertReservationsAsync(cancelled: 1, committed: 2);
    }

    [Fact]
    public async Task A_change_reports_the_conflict_without_writes_after_its_last_attempt()
    {
        await SeedAsync();
        var larger = await SeedLargerComputeProfileAsync();
        var before = await ReadWritesAsync();
        _afterRead = _ => AdvanceRevisionAsync();

        var error = (await Mediator.Send(RedisTestData.ConfigureRedis(tags: "mine") with { ComputeProfile = larger }))
            .AssertRefused<ResourceDeploymentMutationError>();

        Assert.IsType<ResourceDeploymentChanged>(error.Value);
        Assert.Equal(MaxAttempts, _reads);
        Assert.Equal(before, await ReadWritesAsync());
        await AssertReservationsAsync(cancelled: MaxAttempts, committed: 1);
    }

    [Fact]
    public async Task A_repeated_attempt_still_refuses_a_version_that_the_client_did_not_send()
    {
        var id = await SeedAsync();
        var before = await ReadWritesAsync();
        _afterRead = async read =>
        {
            if (read == 1)
            {
                await AdvanceRevisionAsync();
                return;
            }

            // Somebody else changes the service during the second attempt.
            await DbContext.RedisServices.UpdateOneAsync(
                item => item.Id == id,
                Builders<Redis>.Update.Inc(item => item.Revision, 1));
        };

        (await Mediator.Send(
            RedisTestData.ConfigureRedis(tags: "mine") with
            {
                ExpectedVersions = [new ResourceVersion(id, before.Revision)],
            })).AssertRefused<RedisRevisionChanged>();

        Assert.Equal(2, _reads);
        Assert.Equal(before with { Revision = before.Revision + 1 }, await ReadWritesAsync());
    }

    private async Task<string> SeedAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        return (await Mediator.Send(RedisTestData.CreateRedis(group.Name))).AssertSuccess().RedisId;
    }

    /// <summary>A profile that needs twice the resources, so each attempt has to reserve quota. The metrics exporter adds 10m.</summary>
    private async Task<string> SeedLargerComputeProfileAsync()
    {
        var profile = RedisTestData.SeedComputeProfile(
            ObjectId.GenerateNewId().ToString(),
            requestedCpuMillis: 500,
            requestedMemoryMi: 512,
            isDefault: false);
        await Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles").InsertOneAsync(profile);
        return profile.TechnicalName;
    }

    private async Task AdvanceRevisionAsync()
    {
        var write = await DbContext.ResourceDeployments.UpdateOneAsync(
            FilterDefinition<ResourceDeployment>.Empty,
            Builders<ResourceDeployment>.Update.Inc(item => item.Revision, 1));
        Assert.Equal(1, write.ModifiedCount);
    }

    private async Task<Writes> ReadWritesAsync() => new(
        (await DbContext.RedisServices.Find(FilterDefinition<Redis>.Empty).SingleAsync()).Revision,
        await DbContext.OutboxMessages.CountDocumentsAsync(FilterDefinition<OutboxMessage>.Empty),
        await Fixture.Database
            .GetCollection<TenantAuditRecord>("TenantAuditRecords")
            .CountDocumentsAsync(FilterDefinition<TenantAuditRecord>.Empty),
        QuotaValues.GetValue(
            (await Fixture.Database
                .GetCollection<TenantQuotaUsage>("TenantQuotaUsages")
                .Find(FilterDefinition<TenantQuotaUsage>.Empty)
                .SingleAsync()).Values,
            CpuQuota.QuotaKey));

    private async Task AssertReservationsAsync(int cancelled, int committed)
    {
        var reservations = await Fixture.Database
            .GetCollection<QuotaReservation>("QuotaReservations")
            .Find(FilterDefinition<QuotaReservation>.Empty)
            .ToListAsync();
        Assert.Equal(cancelled + committed, reservations.Count);
        Assert.Equal(cancelled, reservations.Count(item => item.State is CancelledQuotaReservationState));
        Assert.Equal(committed, reservations.Count(item => item.State is CommittedQuotaReservationState));
    }

    private sealed record Writes(
        long Revision,
        long Events,
        long AuditRecords,
        long CpuMillis
    );
}
