// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using Pole.Actors;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Application.Clusters;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Lifecycle;
using Pole.Features.Postgres.Domain;
using Pole.Features.Postgres.Tests.Integration.Infrastructure;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;
using Xunit;

namespace Pole.Features.Postgres.Tests.Integration;

/// <summary>A deleted cluster keeps its volumes for seven days. A user can restore it, or erase it at once.</summary>
public sealed class PostgresRetentionTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const string Name = "postgres-main";

    private readonly SettableTime time = new();

    private Func<Task>? afterRead;

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(time));
        var load = services.Last(item => item.ServiceType == typeof(LoadPostgresClusterByName)).ImplementationFactory!;
        services.AddScoped<LoadPostgresClusterByName>(provider => async (
            tenantId, name,
            cancellationToken) =>
        {
            var read = await ((LoadPostgresClusterByName)load(provider))(tenantId, name, cancellationToken);
            if (afterRead is { } interrupt)
                await interrupt();
            return read;
        });
    }

    [Fact]
    public async Task Deletion_stops_the_cluster_and_keeps_it_until_the_deadline()
    {
        var created = await CreateAsync();
        // A stop reaches the reconciler only when the namespace exists.
        var cells = Fixture.Database.GetCollection<RuntimeCell>("RuntimeCells");
        var cell = await cells.Find(_ => true).SingleAsync();
        await cells.ReplaceOneAsync(
            item => item.Id == cell.Id,
            cell.MarkReady(cell.DesiredGeneration, DateTime.UtcNow));
        var running = await DeploymentAsync();
        var requested = await DbContext.CountOutboxMessagesAsync(
            "pole.resource-deployments/v1/resource-deployment-reconciliation-requested");

        _ = (await Mediator.Send(Delete())).AssertSaved();

        var deleted = await ClusterAsync();
        var lifecycle = Assert.IsType<DeletingPostgresClusterLifecycle>(deleted.Lifecycle);
        Assert.Equal(TimeSpan.FromDays(7), lifecycle.DeletionDeadlineUtc - lifecycle.RequestedAtUtc);
        var stopping = await DeploymentAsync();
        Assert.Equal(running.Id, stopping.Id);
        Assert.Equal(ResourceDeploymentOperation.Apply, stopping.DesiredOperation);
        Assert.True(stopping.DesiredGeneration > running.DesiredGeneration);
        Assert.Equal(
            requested + 1,
            await DbContext.CountOutboxMessagesAsync(
                "pole.resource-deployments/v1/resource-deployment-reconciliation-requested"));

        time.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        await RunJobAsync();
        Assert.Equal(created.ClusterId, (await ClusterAsync()).Id);
        Assert.IsType<DeletingPostgresClusterLifecycle>((await ClusterAsync()).Lifecycle);
        Assert.True(
            (await Mediator.Send(PostgresTestData.CreatePostgres("alpha"))).AssertCreationRefused()
            .IsCreateNameAlreadyExists);
    }

    [Fact]
    public async Task Restore_starts_the_same_cluster_with_a_newer_generation_also_while_it_still_stops()
    {
        await CreateAsync();
        _ = (await Mediator.Send(Delete())).AssertSaved();
        var stopping = await DeploymentAsync();
        Assert.IsNotType<AppliedResourceDeploymentState>(stopping.State);

        _ = (await Mediator.Send(Restore())).AssertSaved();

        Assert.IsType<ActivePostgresClusterLifecycle>((await ClusterAsync()).Lifecycle);
        var starting = await DeploymentAsync();
        Assert.Equal(stopping.Id, starting.Id);
        Assert.Equal(ResourceDeploymentOperation.Apply, starting.DesiredOperation);
        Assert.True(starting.DesiredGeneration > stopping.DesiredGeneration);
        Assert.True((await Mediator.Send(Restore())).AssertRefused().IsRestoreUnavailable);

        time.Advance(TimeSpan.FromDays(30));
        await RunJobAsync();
        Assert.IsType<ActivePostgresClusterLifecycle>((await ClusterAsync()).Lifecycle);
    }

    [Fact]
    public async Task Deadline_erases_the_cluster_and_frees_its_name_and_storage()
    {
        await CreateAsync();
        _ = (await Mediator.Send(Delete())).AssertSaved();
        var stop = await DeploymentAsync();
        time.Advance(TimeSpan.FromDays(7));
        Assert.True((await Mediator.Send(Restore())).AssertRefused().IsRestoreUnavailable);

        await RunJobAsync();

        Assert.IsType<PurgingPostgresClusterLifecycle>((await ClusterAsync()).Lifecycle);
        var removal = await DeploymentAsync();
        Assert.Equal(ResourceDeploymentOperation.Delete, removal.DesiredOperation);
        Assert.True(removal.DesiredGeneration > stop.DesiredGeneration);
        Assert.Equal(10, await UsageAsync(StorageQuota.QuotaKey));
        Assert.True((await Mediator.Send(Restore())).AssertRefused().IsRestoreUnavailable);

        await ConfirmRemovalAsync();

        Assert.Equal(0, await DbContext.Postgres.CountDocumentsAsync(_ => true));
        Assert.Equal(0, await UsageAsync(StorageQuota.QuotaKey));
        Assert.Equal(1L, await DbContext.CountOutboxMessagesAsync("pole.postgres/v1/postgres-cluster-deleted"));
        Assert.Equal(new SystemAuditActorRecord("pole/postgresql-retention"), (await RecordAsync("purged")).Actor);
        _ = (await Mediator.Send(PostgresTestData.CreatePostgres("alpha"))).AssertSaved();
    }

    [Fact]
    public async Task Erasure_ends_the_time_to_restore_at_once_also_while_the_cluster_still_stops()
    {
        await CreateAsync();
        Assert.True((await Mediator.Send(Erase())).AssertRefused().IsEraseUnavailable);
        _ = (await Mediator.Send(Delete())).AssertSaved();
        var deleted = await ClusterAsync();
        Assert.IsNotType<AppliedResourceDeploymentState>((await DeploymentAsync()).State);
        Assert.True((await Mediator.Send(Erase(new ResourceVersion(deleted.Id, 1)))).AssertRefused().IsRevisionChanged);

        _ = (await Mediator.Send(Erase(new ResourceVersion(deleted.Id, deleted.Revision)))).AssertSaved();
        var erased = await ClusterAsync();
        _ = (await Mediator.Send(Erase())).AssertSaved();

        Assert.Equal(erased.Revision, (await ClusterAsync()).Revision);
        Assert.True((await Mediator.Send(Restore())).AssertRefused().IsRestoreUnavailable);
        Assert.Equal(
            new UserAuditActorRecord(PostgresTestData.User.UserId, PostgresTestData.User.Email),
            (await RecordAsync("erasure-requested")).Actor);

        await RunJobAsync();
        await ConfirmRemovalAsync();
        Assert.Equal(0, await DbContext.Postgres.CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task Prepared_cluster_is_erased_without_a_stop()
    {
        await CreateAsync();
        await DbContext.Postgres.UpdateOneAsync(
            _ => true,
            Builders<PostgresCluster>.Update.Set(
                cluster => cluster.Provisioning,
                new PreparedPostgresProvisioning(
                    PostgresBootstrapCredential.Create(
                        ObjectId.GenerateNewId().ToString(),
                        "password",
                        ObjectId.GenerateNewId().ToString()))));
        var before = await DeploymentAsync();

        _ = (await Mediator.Send(Delete())).AssertSaved();

        Assert.Equal(before.DesiredGeneration, (await DeploymentAsync()).DesiredGeneration);
        Assert.True((await Mediator.Send(Restore())).AssertRefused().IsRestoreUnavailable);
        await RunJobAsync();
        Assert.IsType<PurgingPostgresClusterLifecycle>((await ClusterAsync()).Lifecycle);
    }

    [Fact]
    public async Task Deleted_cluster_uses_only_storage_and_needs_the_rest_again_for_a_restore()
    {
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    PostgresTestData.TenantId,
                    QuotaDelta.Create([new QuotaValue(PostgresClusterCountQuota.QuotaKey, 1)]),
                    DateTime.UtcNow));
        await CreateAsync();
        var running = await UsageAsync();

        _ = (await Mediator.Send(Delete())).AssertSaved();
        Assert.Equal((0, 0, 0, 0, 10), await UsageAsync());

        // Another cluster takes the only place, so the deleted one has to wait.
        _ = (await Mediator.Send(PostgresTestData.CreatePostgres("alpha", "postgres-b"))).AssertSaved();
        var generation = (await DeploymentAsync()).DesiredGeneration;
        Assert.True((await Mediator.Send(Restore())).AssertRefused().IsQuota);
        Assert.IsType<DeletingPostgresClusterLifecycle>((await ClusterAsync()).Lifecycle);
        Assert.Equal(generation, (await DeploymentAsync()).DesiredGeneration);

        _ = (await Mediator.Send(Delete("postgres-b"))).AssertSaved();
        _ = (await Mediator.Send(Restore())).AssertSaved();
        Assert.Equal(running with { Storage = 20 }, await UsageAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restore_and_erasure_at_the_same_moment_have_one_winner(bool restoreIsFirst)
    {
        await CreateAsync();
        _ = (await Mediator.Send(Delete())).AssertSaved();
        var deleted = await ClusterAsync();
        var version = new ResourceVersion(deleted.Id, deleted.Revision);
        IMediatorRequest<PostgresCommandOutcome> restore = Restore(version);
        IMediatorRequest<PostgresCommandOutcome> erase = Erase(version);
        var (first, second) = restoreIsFirst ? (restore, erase) : (erase, restore);

        // The second request has read the cluster when the first one is committed.
        afterRead = async () =>
        {
            afterRead = null;
            using var scope = Services.CreateScope();
            scope.ServiceProvider
                .GetRequiredService<ActorContext>()
                .Establish(Services.GetRequiredService<IActorContext>().Current);
            _ = (await scope.ServiceProvider.GetRequiredService<IMediator>().Send(first)).AssertSaved();
        };
        Assert.True((await Mediator.Send(second)).AssertRefused().IsRevisionChanged);

        Assert.Null(afterRead);
        var lifecycle = (await ClusterAsync()).Lifecycle;
        if (restoreIsFirst)
            Assert.IsType<ActivePostgresClusterLifecycle>(lifecycle);
        else
            Assert.True((await ClusterAsync()).IsBeingErased(time.GetUtcNow().UtcDateTime));
    }

    [Fact]
    public async Task Job_starts_an_erasure_only_once()
    {
        await CreateAsync();
        _ = (await Mediator.Send(Delete())).AssertSaved();
        time.Advance(TimeSpan.FromDays(7));
        await RunJobAsync();
        Assert.IsType<PurgingPostgresClusterLifecycle>((await ClusterAsync()).Lifecycle);
        var generation = (await DeploymentAsync()).DesiredGeneration;

        await RunJobAsync();

        Assert.Equal(generation, (await DeploymentAsync()).DesiredGeneration);
    }

    private static DeletePostgres Delete(string name = Name) => new(PostgresTestData.TenantId, name, null, null, null);

    private static RestorePostgres Restore(ResourceVersion? version = null) =>
        new(PostgresTestData.TenantId, Name, Versions(version));

    private static ErasePostgres Erase(ResourceVersion? version = null) =>
        new(PostgresTestData.TenantId, Name, Versions(version));

    private static FSharpOption<ImmutableHashSet<ResourceVersion>>? Versions(ResourceVersion? version) =>
        version is null ? null : FSharpOption<ImmutableHashSet<ResourceVersion>>.Some([version]);

    private async Task<PostgresSaved> CreateAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        return (await Mediator.Send(PostgresTestData.CreatePostgres(group.Name))).AssertSaved();
    }

    private Task<PostgresCluster> ClusterAsync() =>
        DbContext.Postgres.Find(cluster => cluster.Name == Name).SingleAsync();

    private async Task<ResourceDeployment> DeploymentAsync()
    {
        var id = (await ClusterAsync()).Id;
        return await DbContext.ResourceDeployments.Find(deployment => deployment.ResourceId == id).SingleAsync();
    }

    private async Task RunJobAsync()
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PostgresRetentionJob>().ProcessAsync(CancellationToken.None);
    }

    /// <summary>The cluster confirms that the placement is gone, and the consumer of that event finishes.</summary>
    private async Task ConfirmRemovalAsync()
    {
        var cluster = await ClusterAsync();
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
        Assert.True(
            (await Services.GetRequiredService<FinalizePostgresClusterDeletion>()(
                cluster.TenantId,
                cluster.Id,
                CancellationToken.None)).IsPostgresSuccess);
    }

    private async Task<TenantAuditRecord> RecordAsync(string action) => Assert.Single(
        await DbContext.Database
            .GetCollection<TenantAuditRecord>("TenantAuditRecords")
            .Find(record => record.ActionId == "pole/postgresql." + action)
            .ToListAsync());

    private async Task<long> UsageAsync(QuotaKey key) => QuotaValues.GetValue(
        (await Fixture.Database
            .GetCollection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(usage => usage.TenantId == PostgresTestData.TenantId)
            .SingleAsync()).Values,
        key);

    private async Task<(long Cpu, long Memory, long Instances, long Clusters, long Storage)> UsageAsync() => (
        await UsageAsync(CpuQuota.QuotaKey), await UsageAsync(RamQuota.QuotaKey),
        await UsageAsync(WorkloadInstancesQuota.QuotaKey), await UsageAsync(PostgresClusterCountQuota.QuotaKey),
        await UsageAsync(StorageQuota.QuotaKey));

    private sealed class SettableTime : TimeProvider
    {
        private TimeSpan offset;

        public void Advance(TimeSpan by) => offset += by;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }
}
