// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.RedisServices.Application.Common;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Quotas;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed class QuotaUsageReservationTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private static readonly RedisQuotaInput Small = Charging(100, 512);
    private static readonly RedisQuotaInput Large = Charging(300, 256);
    private static readonly CreateQuotaMutation<RedisQuotaInput> Creation = new(Small);

    private IMongoCollection<QuotaReservation> Reservations =>
        Fixture.Database.GetCollection<QuotaReservation>("QuotaReservations");

    private IMongoCollection<TenantQuotaUsage> Usages =>
        Fixture.Database.GetCollection<TenantQuotaUsage>("TenantQuotaUsages");

    private MongoRunTransaction Transactions => Services.GetRequiredService<MongoRunTransaction>();

    [Fact]
    public async Task A_retried_transaction_charges_the_reserved_usage_once()
    {
        var attempts = 0;
        await using (var usage = await ReserveAsync(Services, new CreateQuotaMutation<RedisQuotaInput>(Small)))
            await Transactions.InvokeOutcomeAsync<bool>(async (tx, ct) =>
            {
                attempts++;
                Assert.IsType<QuotaUsageApplied>((await usage.ApplyAsync(tx.Session, ct)).Value);
                if (attempts > 1)
                    return tx.Commit(true);

                var transient = new MongoException("Injected transient failure.");
                transient.AddErrorLabel("TransientTransactionError");
                throw transient;
            });

        Assert.Equal(2, attempts);
        Assert.Equal((100, 512), await UsageAsync());
        Assert.IsType<CommittedQuotaReservationState>((await ReservationAsync()).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_transaction_that_does_not_commit_gives_the_reservation_back(bool fails)
    {
        await using (var usage = await ReserveAsync(Services, new CreateQuotaMutation<RedisQuotaInput>(Small)))
        {
            var run = Transactions.InvokeOutcomeAsync<bool>(async (tx, ct) =>
            {
                await usage.ApplyAsync(tx.Session, ct);
                return fails ? throw new TimeoutException() : tx.Abort(false);
            });
            if (fails)
                await Assert.ThrowsAsync<TimeoutException>(() => run);
            else
                Assert.False(await run);
            Assert.IsType<ActiveQuotaReservationState>((await ReservationAsync()).State);
        }

        Assert.Equal((0, 0), await UsageAsync());
        Assert.IsType<CancelledQuotaReservationState>((await ReservationAsync()).State);
    }

    [Theory]
    [InlineData(typeof(QuotaReservationNotFound))]
    [InlineData(typeof(QuotaReservationCancelled))]
    [InlineData(typeof(QuotaReservationExpired))]
    public async Task A_lost_reservation_charges_nothing(Type error)
    {
        await using (var usage = await ReserveAsync(Services, new CreateQuotaMutation<RedisQuotaInput>(Small)))
        {
            var past = DateTime.UtcNow.AddMinutes(-1);
            if (error == typeof(QuotaReservationNotFound))
                await Reservations.DeleteOneAsync(item => item.TenantId == Data.TenantId);
            else
                await Reservations.UpdateOneAsync(
                    item => item.TenantId == Data.TenantId,
                    Builders<QuotaReservation>.Update.Set(
                        item => item.State,
                        error == typeof(QuotaReservationExpired)
                            ? new ActiveQuotaReservationState(past, past.AddDays(1))
                            : new CancelledQuotaReservationState(past, past.AddDays(1))));

            await Transactions.InvokeOutcomeAsync<bool>(async (tx, ct) =>
            {
                var applied = await usage.ApplyAsync(tx.Session, ct);
                Assert.IsType(error, Assert.IsType<QuotaReservationCommitError>(applied.Value).Value);
                return tx.Commit(true);
            });
        }

        Assert.Equal((0, 0), await UsageAsync());
    }

    [Fact]
    public async Task An_update_reserves_growth_and_releases_the_rest_in_the_same_transaction()
    {
        await SeedUsageAsync();

        await using (var usage = await ReserveAsync(Services, new UpdateQuotaMutation<RedisQuotaInput>(Small, Large)))
        {
            Assert.Equal([new QuotaValue(CpuQuota.QuotaKey, 200)], (await ReservationAsync()).Delta);
            await Transactions.InvokeOutcomeAsync<bool>(async (tx, ct) =>
            {
                await usage.ApplyAsync(tx.Session, ct);
                return tx.Commit(true);
            });
        }

        Assert.Equal((1200, 1792), await UsageAsync());
    }

    [Theory]
    [InlineData(0, 512, null)]
    [InlineData(-50, 512, null)]
    [InlineData(0, 4096, "MemoryMi")]
    [InlineData(50, 0, "CpuMillis")]
    [InlineData(50, 512, "CpuMillis")]
    public async Task An_exceeded_quota_refuses_only_its_own_increases(
        long cpu,
        long memory,
        string? refusedBy)
    {
        await SeedUsageAsync();
        await SeedLimitsAsync(cpu: 500, memory: 4096);

        var outcome = await TryReserveAsync(Services, Change(cpu, memory));

        if (refusedBy is null)
        {
            Assert.IsAssignableFrom<ReservedQuotaUsage>(outcome.Value);
            Assert.Equal([new QuotaValue(RamQuota.QuotaKey, memory)], (await ReservationAsync()).Delta);
            return;
        }

        var exceeded = Assert.IsType<QuotaExceeded>(Assert.IsType<QuotaReservationError>(outcome.Value).Value);
        Assert.Equal(refusedBy, exceeded.Quota.Value);
        Assert.Equal(refusedBy == CpuQuota.QuotaKey.Value ? cpu : memory, exceeded.Requested);
    }

    [Fact]
    public async Task Concurrent_changes_cannot_exceed_a_limit_together_while_another_quota_is_exceeded()
    {
        await SeedUsageAsync();
        await SeedLimitsAsync(cpu: 500, memory: 3072);
        using var otherScope = Services.CreateScope();

        var outcomes = await Task.WhenAll(
            TryReserveAsync(Services, Change(cpu: 0, memory: 1024)),
            TryReserveAsync(otherScope.ServiceProvider, Change(cpu: 0, memory: 1024)));

        Assert.Single(outcomes, outcome => outcome is ReservedQuotaUsage);
        var refused = Assert.Single(outcomes.Select(outcome => outcome.Value).OfType<QuotaReservationError>());
        Assert.Equal(new QuotaExceeded(RamQuota.QuotaKey, 3072, 1024, 3072), refused.Value);
    }

    /// <summary>A stopped server disposes nothing, so these tests keep the first reservation without disposing it.</summary>
    [Fact]
    public async Task A_repeated_creation_replaces_only_the_reservation_of_its_own_earlier_attempt()
    {
        var otherTenant = ObjectId.GenerateNewId().ToString();
        await SeedLimitsAsync(cpu: 200, memory: 1024);
        _ = await ReserveAsync(Services, Creation);
        _ = Reserved(await TryReserveAsync(Services, Creation, resource: "other"));
        _ = Reserved(await TryReserveAsync(Services, Creation, tenantId: otherTenant));

        await using var repeated = await ReserveAsync(Services, Creation);

        var own = await Reservations.Find(item => item.TenantId == Data.TenantId).ToListAsync();
        Assert.Equal(3, own.Count);
        var other = Assert.Single(own, item => item.ResourceKey == QuotaResourceKey.Create("test", "other"));
        Assert.IsType<ActiveQuotaReservationState>(other.State);
        Assert.Single(own, item => item.State is CancelledQuotaReservationState && item != other);
        Assert.Single(own, item => item.State is ActiveQuotaReservationState && item != other);
        var foreign = await Reservations.Find(item => item.TenantId == otherTenant).SingleAsync();
        Assert.IsType<ActiveQuotaReservationState>(foreign.State);
        // The other resource still counts, so the limit has no room for a third one.
        Assert.IsType<QuotaReservationError>((await TryReserveAsync(Services, Creation, resource: "third")).Value);
    }

    [Fact]
    public async Task A_refused_repeated_creation_keeps_the_earlier_reservation()
    {
        _ = await ReserveAsync(Services, Creation);
        await SeedLimitsAsync(cpu: 50, memory: 1024);

        Assert.IsType<QuotaReservationError>((await TryReserveAsync(Services, Creation)).Value);

        Assert.IsType<ActiveQuotaReservationState>((await ReservationAsync()).State);
    }

    [Fact]
    public async Task An_earlier_attempt_that_still_runs_saves_nothing_after_it_was_replaced()
    {
        await using var earlier = await ReserveAsync(Services, Creation);
        await using var repeated = await ReserveAsync(Services, Creation);

        Assert.IsType<QuotaReservationCancelled>(
            Assert.IsType<QuotaReservationCommitError>((await ApplyAndCommitAsync(earlier)).Value).Value);
        Assert.IsType<QuotaUsageApplied>((await ApplyAndCommitAsync(repeated)).Value);

        Assert.Equal((100, 512), await UsageAsync());
    }

    [Fact]
    public async Task Two_attempts_at_the_same_moment_leave_one_reservation()
    {
        await SeedLimitsAsync(cpu: 100, memory: 512);
        using var otherScope = Services.CreateScope();

        var outcomes = await Task.WhenAll(
            TryReserveAsync(Services, Creation),
            TryReserveAsync(otherScope.ServiceProvider, Creation));

        Assert.All(outcomes, outcome => Reserved(outcome));
        var reservations = await Reservations.Find(item => item.TenantId == Data.TenantId).ToListAsync();
        Assert.Equal(2, reservations.Count);
        var active = Assert.Single(reservations, item => item.State is ActiveQuotaReservationState);
        Assert.Equal(
            [new QuotaValue(CpuQuota.QuotaKey, 100), new QuotaValue(RamQuota.QuotaKey, 512)],
            active.Delta.Where(value => value.Key == CpuQuota.QuotaKey || value.Key == RamQuota.QuotaKey));
    }

    [Fact]
    public async Task Changes_of_one_resource_do_not_replace_each_other()
    {
        await SeedUsageAsync();
        _ = await ReserveAsync(Services, Change(cpu: 100, memory: 0));
        await using var second = await ReserveAsync(Services, Change(cpu: 200, memory: 0));

        var reservations = await Reservations.Find(item => item.TenantId == Data.TenantId).ToListAsync();
        Assert.Equal(2, reservations.Count);
        Assert.All(reservations, item => Assert.IsType<ActiveQuotaReservationState>(item.State));
    }

    /// <summary>The storage limit is one number for all resource types and storage profiles of a tenant.</summary>
    [Fact]
    public async Task Redis_and_PostgreSQL_cannot_exceed_the_shared_storage_limit_together()
    {
        await SeedStorageLimitAsync(Data.TenantId, 39);
        var otherTenant = ObjectId.GenerateNewId().ToString();
        await SeedStorageLimitAsync(otherTenant, 39);
        using var otherScope = Services.CreateScope();

        var outcomes = await Task.WhenAll(
            TryReserveStorageAsync(Services, Data.TenantId, RedisQuotaInput.Create(100, 128, storageGb: 10)),
            TryReserveStorageAsync(
                otherScope.ServiceProvider,
                Data.TenantId,
                PostgresQuotaInputModule.create(250, 256, storageGb: 10, instances: 3)));

        Assert.Single(outcomes, outcome => outcome is ReservedQuotaUsage);
        var refused = Assert.Single(outcomes.Select(outcome => outcome.Value).OfType<QuotaReservationError>());
        var exceeded = Assert.IsType<QuotaExceeded>(refused.Value);
        Assert.Equal(StorageQuota.QuotaKey, exceeded.Quota);
        Assert.Equal(39, exceeded.Limit);
        Assert.Equal(40, exceeded.Requested + exceeded.Current);
        Reserved(
            await TryReserveStorageAsync(
                Services,
                otherTenant,
                PostgresQuotaInputModule.create(250, 256, storageGb: 13, instances: 3)));
    }

    [Fact]
    public async Task A_joined_scope_can_release_usage_but_cannot_reserve_it()
    {
        await SeedUsageAsync();

        await RunJoinedAsync(commit: true, growth: true);
        Assert.Equal((1000, 2048), await UsageAsync());

        await RunJoinedAsync(commit: false, growth: false);
        Assert.Equal((1000, 2048), await UsageAsync());

        await RunJoinedAsync(commit: true, growth: false);
        Assert.Equal((900, 1536), await UsageAsync());
        Assert.False(await Reservations.Find(item => item.TenantId == Data.TenantId).AnyAsync());
    }

    [Fact]
    public async Task The_executor_refuses_to_leave_a_joined_transaction()
    {
        await Transactions.InvokeOutcomeAsync<bool>(async (tx, ct) =>
        {
            using var scope = Join(tx);
            await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ServiceProvider
                .GetRequiredService<IQuotaAdmissionExecutor>()
                .ExecuteOutcomeAsync(
                    new ExecuteQuotaAdmissionRequest<RedisQuotaInput, TestQuotaOutcome>(
                        Data.TenantId,
                        QuotaResourceKey.Create("test", "joined"),
                        new DeleteQuotaMutation<RedisQuotaInput>(Small),
                        error => new TestQuotaOutcome(error),
                        (_, _) => throw new InvalidOperationException("The mutation must not run.")),
                    ct));
            return tx.Abort(false);
        });
    }

    private async Task RunJoinedAsync(bool commit, bool growth) =>
        await Transactions.InvokeOutcomeAsync<bool>(async (tx, ct) =>
        {
            using var scope = Join(tx);
            if (growth)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => ReserveAsync(
                    scope.ServiceProvider,
                    new CreateQuotaMutation<RedisQuotaInput>(Small)));
                return tx.Commit(true);
            }

            await using var usage = await ReserveAsync(
                scope.ServiceProvider,
                new DeleteQuotaMutation<RedisQuotaInput>(Small));
            await scope.ServiceProvider
                .GetRequiredService<CommandTransactions>()
                .InvokeOutcomeAsync<bool>(
                    async (joined, token) =>
                    {
                        await usage.ApplyAsync(joined.Session, token);
                        return joined.Commit(true);
                    },
                    ct);
            return commit ? tx.Commit(true) : tx.Abort(false);
        });

    private IServiceScope Join(MongoTransactionContext<bool> owner)
    {
        var scope = Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CommandTransactions>().Join(owner.AllowJoin());
        return scope;
    }

    private Task<ApplyQuotaUsageOutcome> ApplyAndCommitAsync(ReservedQuotaUsage usage) =>
        Transactions.InvokeOutcomeAsync<ApplyQuotaUsageOutcome>(async (tx, ct) =>
            tx.Commit(await usage.ApplyAsync(tx.Session, ct)));

    private async Task<ReservedQuotaUsage> ReserveAsync(
        IServiceProvider services,
        QuotaMutation<RedisQuotaInput> mutation) => Reserved(await TryReserveAsync(services, mutation));

    private static ReservedQuotaUsage Reserved(ReserveQuotaUsageOutcome outcome) =>
        Assert.IsAssignableFrom<ReservedQuotaUsage>(outcome.Value);

    private Task<ReserveQuotaUsageOutcome> TryReserveAsync(
        IServiceProvider services,
        QuotaMutation<RedisQuotaInput> mutation,
        string? tenantId = null,
        string resource = "reservation") => services.GetRequiredService<IQuotaUsageReservation>()
        .ReserveAsync(
            new ReserveQuotaUsageRequest<RedisQuotaInput>(
                tenantId ?? Data.TenantId,
                QuotaResourceKey.Create("test", resource),
                mutation),
            default);

    private static UpdateQuotaMutation<RedisQuotaInput> Change(long cpu, long memory) =>
        new(Small, Charging(100 + cpu, 512 + memory));

    /// <summary>The input of a service that is charged these totals, including its metrics exporter.</summary>
    private static RedisQuotaInput Charging(long cpu, long memory) => RedisQuotaInput.Create(
        cpu - RedisMetricsExporter.RequestedCpuMillis,
        memory - RedisMetricsExporter.RequestedMemoryMi,
        storageGb: 1);

    private static Task<ReserveQuotaUsageOutcome> TryReserveStorageAsync<TSpec>(
        IServiceProvider services,
        string tenantId,
        TSpec input) => services.GetRequiredService<IQuotaUsageReservation>()
        .ReserveAsync(
            new ReserveQuotaUsageRequest<TSpec>(
                tenantId,
                QuotaResourceKey.Create(typeof(TSpec).Name, "storage"),
                new CreateQuotaMutation<TSpec>(input)),
            default);

    private Task SeedStorageLimitAsync(string tenantId, long limitGb) => Fixture.Database
        .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
        .InsertOneAsync(
            QuotaDomainFactory.CreatePolicy(
                tenantId,
                QuotaDelta.From(StorageQuota.QuotaKey, limitGb),
                DateTime.UtcNow));

    private Task SeedLimitsAsync(long cpu, long memory) => Fixture.Database
        .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
        .InsertOneAsync(
            QuotaDomainFactory.CreatePolicy(
                Data.TenantId,
                QuotaDelta.Create([new QuotaValue(CpuQuota.QuotaKey, cpu), new QuotaValue(RamQuota.QuotaKey, memory)]),
                DateTime.UtcNow));

    private Task SeedUsageAsync() => Usages.InsertOneAsync(
        QuotaDomainFactory.CreateUsage(Data.TenantId, DateTime.UtcNow) with
        {
            Values = ImmutableList.Create(
                new QuotaValue(CpuQuota.QuotaKey, 1000),
                new QuotaValue(RamQuota.QuotaKey, 2048)),
        });

    private async Task<(long Cpu, long Memory)> UsageAsync()
    {
        var usage = await Usages.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        return (QuotaValues.GetValue(usage.Values, CpuQuota.QuotaKey),
            QuotaValues.GetValue(usage.Values, RamQuota.QuotaKey));
    }

    private Task<QuotaReservation> ReservationAsync() =>
        Reservations.Find(item => item.TenantId == Data.TenantId).SingleAsync();
}
