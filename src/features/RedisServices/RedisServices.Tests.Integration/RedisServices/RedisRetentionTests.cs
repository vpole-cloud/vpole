// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using Pole.Actors;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Lifecycle;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.RedisServices.Tests.Integration.Infrastructure;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Mediator;
using Xunit;

namespace Pole.Features.RedisServices.Tests.Integration.RedisServices;

/// <summary>A deleted service keeps its volume for seven days. A user can restore it, or erase it at once.</summary>
public sealed class RedisRetentionTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const string Name = "redis-main";

    private readonly SettableTime time = new();

    private Func<Task>? afterRead;

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(time));
        var load = services.Last(item => item.ServiceType == typeof(LoadRedisByName)).ImplementationFactory!;
        services.AddScoped<LoadRedisByName>(provider => async (
            tenantId, name,
            cancellationToken) =>
        {
            var read = await ((LoadRedisByName)load(provider))(tenantId, name, cancellationToken);
            if (afterRead is { } interrupt)
                await interrupt();
            return read;
        });
    }

    [Fact]
    public async Task Deletion_stops_the_service_and_keeps_it_until_the_deadline()
    {
        var created = await CreateAsync();
        // A stop reaches the reconciler only when the namespace exists.
        var cells = Fixture.Database.GetCollection<RuntimeCell>("RuntimeCells");
        var cell = await cells.Find(_ => true).SingleAsync();
        await cells.ReplaceOneAsync(
            item => item.Id == cell.Id,
            cell.MarkReady(cell.DesiredGeneration, DateTime.UtcNow));
        var running = await DeploymentAsync();
        Assert.Equal(new(Resources: 1, Tenants: 1, DeletedResources: 0), await ComputeUsageAsync(running));
        var requested = await DbContext.CountOutboxMessagesAsync(
            "pole.resource-deployments/v1/resource-deployment-reconciliation-requested");

        _ = (await Mediator.Send(RedisTestData.DeleteRedis())).AssertSuccess();

        var deleted = await RedisAsync();
        var lifecycle = Assert.IsType<DeletingRedisLifecycle>(deleted.Lifecycle);
        Assert.Equal(TimeSpan.FromDays(7), lifecycle.DeletionDeadlineUtc - lifecycle.RequestedAtUtc);
        var stopping = await DeploymentAsync();
        Assert.Equal(running.Id, stopping.Id);
        Assert.Equal(ResourceDeploymentOperation.Apply, stopping.DesiredOperation);
        Assert.True(stopping.DesiredGeneration > running.DesiredGeneration);
        Assert.Equal(new(Resources: 1, Tenants: 1, DeletedResources: 1), await ComputeUsageAsync(stopping));
        Assert.Equal(
            requested + 1,
            await DbContext.CountOutboxMessagesAsync(
                "pole.resource-deployments/v1/resource-deployment-reconciliation-requested"));

        time.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        await RunJobAsync();
        Assert.Equal(created.RedisId, (await RedisAsync()).Id);
        Assert.IsType<DeletingRedisLifecycle>((await RedisAsync()).Lifecycle);
        (await Mediator.Send(RedisTestData.CreateRedis("alpha"))).AssertRefused<RedisServiceNameAlreadyExists>();
    }

    [Fact]
    public async Task Restore_starts_the_same_service_with_a_newer_generation_also_while_it_still_stops()
    {
        await CreateAsync();
        _ = (await Mediator.Send(RedisTestData.DeleteRedis())).AssertSuccess();
        var stopping = await DeploymentAsync();
        Assert.IsNotType<AppliedResourceDeploymentState>(stopping.State);

        _ = (await Mediator.Send(Restore())).AssertSuccess();

        Assert.IsType<ActiveRedisLifecycle>((await RedisAsync()).Lifecycle);
        var starting = await DeploymentAsync();
        Assert.Equal(stopping.Id, starting.Id);
        Assert.Equal(ResourceDeploymentOperation.Apply, starting.DesiredOperation);
        Assert.True(starting.DesiredGeneration > stopping.DesiredGeneration);
        Assert.Equal(new(Resources: 1, Tenants: 1, DeletedResources: 0), await ComputeUsageAsync(starting));
        (await Mediator.Send(Restore())).AssertRefused<RedisRestoreUnavailable>();

        time.Advance(TimeSpan.FromDays(30));
        await RunJobAsync();
        Assert.IsType<ActiveRedisLifecycle>((await RedisAsync()).Lifecycle);
    }

    [Fact]
    public async Task Deadline_erases_the_service_and_frees_its_name_and_storage()
    {
        await CreateAsync();
        _ = (await Mediator.Send(RedisTestData.DeleteRedis())).AssertSuccess();
        var stop = await DeploymentAsync();
        time.Advance(TimeSpan.FromDays(7));
        (await Mediator.Send(Restore())).AssertRefused<RedisRestoreUnavailable>();

        await RunJobAsync();

        Assert.IsType<PurgingRedisLifecycle>((await RedisAsync()).Lifecycle);
        var removal = await DeploymentAsync();
        Assert.Equal(ResourceDeploymentOperation.Delete, removal.DesiredOperation);
        Assert.True(removal.DesiredGeneration > stop.DesiredGeneration);
        Assert.Equal(5, await UsageAsync(StorageQuota.QuotaKey));
        (await Mediator.Send(Restore())).AssertRefused<RedisRestoreUnavailable>();

        await ConfirmRemovalAsync();

        Assert.Equal(0, await DbContext.RedisServices.CountDocumentsAsync(_ => true));
        Assert.Equal(0, await UsageAsync(StorageQuota.QuotaKey));
        Assert.Equal(1L, await DbContext.CountOutboxMessagesAsync("pole.redis/v1/redis-service-deleted"));
        Assert.Equal(new SystemAuditActorRecord("pole/redis-retention"), (await RecordAsync("purged")).Actor);
        _ = (await Mediator.Send(RedisTestData.CreateRedis("alpha"))).AssertSuccess();
    }

    [Fact]
    public async Task Erasure_ends_the_time_to_restore_at_once_also_while_the_service_still_stops()
    {
        await CreateAsync();
        (await Mediator.Send(Erase())).AssertRefused<RedisEraseUnavailable>();
        _ = (await Mediator.Send(RedisTestData.DeleteRedis())).AssertSuccess();
        var deleted = await RedisAsync();
        Assert.IsNotType<AppliedResourceDeploymentState>((await DeploymentAsync()).State);
        (await Mediator.Send(Erase() with { ExpectedVersions = [new ResourceVersion(deleted.Id, 1)] }))
            .AssertRefused<RedisRevisionChanged>();

        _ = (await Mediator.Send(
            Erase() with { ExpectedVersions = [new ResourceVersion(deleted.Id, deleted.Revision)] })).AssertSuccess();
        var erased = await RedisAsync();
        _ = (await Mediator.Send(Erase())).AssertSuccess();

        Assert.Equal(erased.Revision, (await RedisAsync()).Revision);
        (await Mediator.Send(Restore())).AssertRefused<RedisRestoreUnavailable>();
        Assert.Equal(
            new UserAuditActorRecord(RedisTestData.User.UserId, RedisTestData.User.Email),
            (await RecordAsync("erasure-requested")).Actor);

        await RunJobAsync();
        await ConfirmRemovalAsync();
        Assert.Equal(0, await DbContext.RedisServices.CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task Prepared_service_is_erased_without_a_stop()
    {
        await CreateAsync();
        await DbContext.RedisServices.UpdateOneAsync(
            _ => true,
            Builders<Redis>.Update.Set<RedisLifecycle>(redis => redis.Lifecycle, new PreparedRedisLifecycle()));
        var before = await DeploymentAsync();

        _ = (await Mediator.Send(RedisTestData.DeleteRedis())).AssertSuccess();

        Assert.Equal(before.DesiredGeneration, (await DeploymentAsync()).DesiredGeneration);
        (await Mediator.Send(Restore())).AssertRefused<RedisRestoreUnavailable>();
        await RunJobAsync();
        Assert.IsType<PurgingRedisLifecycle>((await RedisAsync()).Lifecycle);
    }

    [Fact]
    public async Task Deleted_service_uses_only_storage_and_needs_the_rest_again_for_a_restore()
    {
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    RedisTestData.TenantId,
                    QuotaDelta.Create([new QuotaValue(RedisServiceCountQuota.QuotaKey, 1)]),
                    DateTime.UtcNow));
        await CreateAsync();
        var running = await UsageAsync();

        _ = (await Mediator.Send(RedisTestData.DeleteRedis())).AssertSuccess();
        Assert.Equal((0, 0, 0, 0, 5), await UsageAsync());

        // Another service takes the only place, so the deleted one has to wait.
        _ = (await Mediator.Send(RedisTestData.CreateRedis("alpha", "redis-b"))).AssertSuccess();
        var generation = (await DeploymentAsync()).DesiredGeneration;
        (await Mediator.Send(Restore())).AssertRefused<QuotaExecutionError>();
        Assert.IsType<DeletingRedisLifecycle>((await RedisAsync()).Lifecycle);
        Assert.Equal(generation, (await DeploymentAsync()).DesiredGeneration);

        _ = (await Mediator.Send(RedisTestData.DeleteRedis("redis-b"))).AssertSuccess();
        _ = (await Mediator.Send(Restore())).AssertSuccess();
        Assert.Equal(running with { Storage = 10 }, await UsageAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restore_and_erasure_at_the_same_moment_have_one_winner(bool restoreIsFirst)
    {
        await CreateAsync();
        _ = (await Mediator.Send(RedisTestData.DeleteRedis())).AssertSuccess();
        var deleted = await RedisAsync();
        ImmutableHashSet<ResourceVersion> version = [new(deleted.Id, deleted.Revision)];
        IMediatorRequest<RedisCommandOutcome> restore = Restore() with { ExpectedVersions = version };
        IMediatorRequest<RedisCommandOutcome> erase = Erase() with { ExpectedVersions = version };
        var (first, second) = restoreIsFirst ? (restore, erase) : (erase, restore);

        // The second request has read the service when the first one is committed.
        afterRead = async () =>
        {
            afterRead = null;
            using var scope = Services.CreateScope();
            scope.ServiceProvider
                .GetRequiredService<ActorContext>()
                .Establish(Services.GetRequiredService<IActorContext>().Current);
            _ = (await scope.ServiceProvider.GetRequiredService<IMediator>().Send(first)).AssertSuccess();
        };
        (await Mediator.Send(second)).AssertRefused<RedisRevisionChanged>();

        Assert.Null(afterRead);
        var lifecycle = (await RedisAsync()).Lifecycle;
        if (restoreIsFirst)
            Assert.IsType<ActiveRedisLifecycle>(lifecycle);
        else
            Assert.True(lifecycle.IsBeingErased(time.GetUtcNow().UtcDateTime));
    }

    [Fact]
    public async Task Job_starts_an_erasure_only_once()
    {
        await CreateAsync();
        _ = (await Mediator.Send(RedisTestData.DeleteRedis())).AssertSuccess();
        time.Advance(TimeSpan.FromDays(7));
        await RunJobAsync();
        Assert.IsType<PurgingRedisLifecycle>((await RedisAsync()).Lifecycle);
        var generation = (await DeploymentAsync()).DesiredGeneration;

        await RunJobAsync();

        Assert.Equal(generation, (await DeploymentAsync()).DesiredGeneration);
    }

    private static RestoreRedis Restore() => new(RedisTestData.TenantId, Name);

    private static EraseRedis Erase() => new(RedisTestData.TenantId, Name);

    private async Task<RedisSaved> CreateAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        return (await Mediator.Send(RedisTestData.CreateRedis(group.Name))).AssertSuccess();
    }

    private Task<Redis> RedisAsync() => DbContext.RedisServices.Find(redis => redis.Name == Name).SingleAsync();

    private async Task<ResourceDeployment> DeploymentAsync()
    {
        var id = (await RedisAsync()).Id;
        return await DbContext.ResourceDeployments.Find(deployment => deployment.ResourceId == id).SingleAsync();
    }

    private async Task<ComputeProfileUsage> ComputeUsageAsync(ResourceDeployment deployment)
    {
        using var scope = Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<CountComputeProfileUsage>()(
            deployment.ResolvedPlacement.Compute.ComputeProfileId);
    }

    private async Task RunJobAsync()
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<RedisRetentionJob>().ProcessAsync(CancellationToken.None);
    }

    /// <summary>The cluster confirms that the placement is gone, and the consumer of that event finishes.</summary>
    private async Task ConfirmRemovalAsync()
    {
        var redis = await RedisAsync();
        var deployment = await DeploymentAsync();
        var claim = ObjectId.GenerateNewId().ToString();
        var now = deployment.UpdatedAtUtc.AddSeconds(1);
        var pending = deployment with
        {
            State = new PendingResourceDeploymentState(
                deployment.DesiredGeneration,
                ResourceDeploymentOperation.Delete,
                AttemptCount: 0,
                deployment.UpdatedAtUtc),
        };
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            item => item.Id == deployment.Id,
            pending.Start(
                    deployment.DesiredGeneration,
                    ResourceDeploymentOperation.Delete,
                    claim,
                    now,
                    now.AddMinutes(1))
                .Complete(
                    deployment.DesiredGeneration,
                    ResourceDeploymentOperation.Delete,
                    claim,
                    [],
                    now.AddSeconds(1)));
        Assert.IsType<RedisDeletionFinalized>(
            (await Services.GetRequiredService<FinalizeRedisDeletion>()(redis.TenantId, redis.Id)).Value);
    }

    private async Task<TenantAuditRecord> RecordAsync(string action) => Assert.Single(
        await DbContext.Database
            .GetCollection<TenantAuditRecord>("TenantAuditRecords")
            .Find(record => record.ActionId == "pole/redis." + action)
            .ToListAsync());

    private async Task<long> UsageAsync(QuotaKey key) => QuotaValues.GetValue(
        (await Fixture.Database
            .GetCollection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(usage => usage.TenantId == RedisTestData.TenantId)
            .SingleAsync()).Values,
        key);

    private async Task<(long Cpu, long Memory, long Instances, long Services, long Storage)> UsageAsync() => (
        await UsageAsync(CpuQuota.QuotaKey), await UsageAsync(RamQuota.QuotaKey),
        await UsageAsync(WorkloadInstancesQuota.QuotaKey), await UsageAsync(RedisServiceCountQuota.QuotaKey),
        await UsageAsync(StorageQuota.QuotaKey));

    private sealed class SettableTime : TimeProvider
    {
        private TimeSpan offset;

        public void Advance(TimeSpan by) => offset += by;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }
}
