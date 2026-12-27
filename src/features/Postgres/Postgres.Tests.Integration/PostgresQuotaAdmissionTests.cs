// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.FSharp.Core;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Creation;
using Pole.Features.Postgres.Application.Endpoints;
using Pole.Features.Postgres.Tests.Integration.Infrastructure;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Mediator;
using Xunit;

namespace Pole.Features.Postgres.Tests.Integration;

public sealed class PostgresQuotaAdmissionTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private IMongoCollection<QuotaReservation> QuotaReservations =>
        Fixture.Database.GetCollection<QuotaReservation>("QuotaReservations");

    private IMongoCollection<TenantQuotaPolicy> QuotaPolicies =>
        Fixture.Database.GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies");

    private IMongoCollection<TenantQuotaUsage> QuotaUsages =>
        Fixture.Database.GetCollection<TenantQuotaUsage>("TenantQuotaUsages");

    [Fact]
    public async Task PostgresCreate_ChargesCpuMemoryAndClusterQuota()
    {
        await SeedPolicyAsync(
            PostgresTestData.TenantId,
            [
                new QuotaValue(CpuQuota.QuotaKey, 1000),
                new QuotaValue(RamQuota.QuotaKey, 256),
                new QuotaValue(WorkloadInstancesQuota.QuotaKey, 1),
                new QuotaValue(PostgresClusterCountQuota.QuotaKey, 1),
            ]);
        var resourceGroup = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());

        var first = await Mediator.Send(PostgresTestData.CreatePostgresClusterRequest(resourceGroup.Id, "postgres-a"));
        _ = first.AssertCreated();

        var second = await Mediator.Send(PostgresTestData.CreatePostgresClusterRequest(resourceGroup.Id, "postgres-b"));
        var outcome = second.AssertSuccess();
        var error = Assert.IsType<CreatePostgresClusterOutcome.CreatePostgresClusterRejected>(outcome).Item;
        var quota = Assert.IsType<CreatePostgresClusterError.CreateQuota>(error).Item;
        Assert.IsType<QuotaExecutionError>(quota);

        var usage = await GetUsageAsync(PostgresTestData.TenantId);
        Assert.Equal(250, QuotaValues.GetValue(usage.Values, CpuQuota.QuotaKey));
        Assert.Equal(256, QuotaValues.GetValue(usage.Values, RamQuota.QuotaKey));
        Assert.Equal(1, QuotaValues.GetValue(usage.Values, WorkloadInstancesQuota.QuotaKey));
        Assert.Equal(1, QuotaValues.GetValue(usage.Values, PostgresClusterCountQuota.QuotaKey));
    }

    [Fact]
    public async Task A_creation_is_refused_when_its_disk_does_not_fit()
    {
        await SeedStorageLimitAsync(19);
        var group = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        _ = (await Mediator.Send(PostgresTestData.CreatePostgresClusterRequest(group.Id, "postgres-a")))
            .AssertCreated();

        var refused = Assert.IsType<CreatePostgresClusterOutcome.CreatePostgresClusterRejected>(
            (await Mediator.Send(PostgresTestData.CreatePostgresClusterRequest(group.Id, "postgres-b")))
            .AssertSuccess());

        AssertExceeded(
            new QuotaExceeded(StorageQuota.QuotaKey, 19, 10, 10),
            Assert.IsType<CreatePostgresClusterError.CreateQuota>(refused.Item).Item);
        Assert.Equal(10, await StorageAsync());
    }

    /// <summary>Every instance has its own disk, so both numbers change the usage.</summary>
    [Fact]
    public async Task Storage_follows_the_size_and_the_number_of_instances_until_the_deletion()
    {
        await SeedStorageLimitAsync(60);
        var group = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        var id = (await Mediator.Send(PostgresTestData.CreatePostgresClusterRequest(group.Id))).AssertCreated().Id;
        Assert.Equal(10, await StorageAsync());

        _ = (await UpdateAsync(id, 1, instances: 3)).AssertUpdated();
        Assert.Equal(30, await StorageAsync());
        _ = (await UpdateAsync(id, 2, storage: 20)).AssertUpdated();
        Assert.Equal(60, await StorageAsync());

        // The limit is used up: neither a larger disk nor another instance fits, and nothing stays reserved.
        await AssertRefusedAsync(await UpdateAsync(id, 3, storage: 21), requested: 3);
        await AssertRefusedAsync(await UpdateAsync(id, 3, instances: 4), requested: 20);

        _ = (await UpdateAsync(id, 3, instances: 1)).AssertUpdated();
        Assert.Equal(20, await StorageAsync());
        _ = await Mediator.Send(
            new DeletePostgresClusterRequest(id, PostgresTestData.TenantId, user: PostgresTestData.User));
        Assert.Equal(0, await StorageAsync());

        async Task AssertRefusedAsync(MediatorResult<UpdatePostgresClusterOutcome> result, long requested)
        {
            var refused = Assert.IsType<UpdatePostgresClusterOutcome.UpdatePostgresClusterRejected>(
                result.AssertSuccess());
            AssertExceeded(
                new QuotaExceeded(StorageQuota.QuotaKey, 60, requested, 60),
                Assert.IsType<UpdatePostgresClusterError.UpdateQuota>(refused.Item).Item);
            Assert.Equal(60, await StorageAsync());
            await AssertNothingReservedAsync();
        }
    }

    [Fact]
    public async Task A_change_that_loses_against_another_one_gives_its_storage_back()
    {
        var group = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        var id = (await Mediator.Send(PostgresTestData.CreatePostgresClusterRequest(group.Id))).AssertCreated().Id;

        var outcomes = await Task.WhenAll(UpdateAsync(id, 1, storage: 25), UpdateAsync(id, 1, storage: 30));

        Assert.Single(
            outcomes,
            result => result.AssertSuccess() is UpdatePostgresClusterOutcome.PostgresClusterUpdated);
        var saved = await DbContext.Postgres.Find(cluster => cluster.Id == id).SingleAsync();
        Assert.Equal(saved.Spec.Storage, await StorageAsync());
        await AssertNothingReservedAsync();
    }

    private Task<MediatorResult<UpdatePostgresClusterOutcome>> UpdateAsync(
        string id,
        long revision,
        int? instances = null,
        int? storage = null) => Mediator.Send(
        new UpdatePostgresClusterRequest(
            id,
            new UpdatePostgresClusterRequestBody(
                revision,
                instances is { } count ? FSharpOption<int>.Some(count) : FSharpOption<int>.None,
                storage is { } size ? FSharpOption<int>.Some(size) : FSharpOption<int>.None,
                FSharpOption<string>.None,
                null),
            PostgresTestData.TenantId,
            user: PostgresTestData.User));

    private static void AssertExceeded(QuotaExceeded expected, QuotaExecutionError error) => Assert.Equal(
        expected,
        Assert.IsType<QuotaReservationError>(error.Value).Value);

    private async Task AssertNothingReservedAsync() => Assert.DoesNotContain(
        await QuotaReservations.Find(item => item.TenantId == PostgresTestData.TenantId).ToListAsync(),
        item => item.State is ActiveQuotaReservationState);

    private Task SeedStorageLimitAsync(long limitGb) => SeedPolicyAsync(
        PostgresTestData.TenantId,
        [new QuotaValue(StorageQuota.QuotaKey, limitGb)]);

    private async Task<long> StorageAsync() => QuotaValues.GetValue(
        (await GetUsageAsync(PostgresTestData.TenantId)).Values,
        StorageQuota.QuotaKey);

    private async Task SeedPolicyAsync(string tenantId, IEnumerable<QuotaValue> limits)
    {
        var policy = QuotaDomainFactory.CreatePolicy(tenantId, QuotaDelta.Create(limits), DateTime.UtcNow);
        await QuotaPolicies.InsertOneAsync(policy);
    }

    private async Task<TenantQuotaUsage> GetUsageAsync(string tenantId) =>
        await QuotaUsages.Find(usage => usage.TenantId == tenantId).SingleAsync();
}
