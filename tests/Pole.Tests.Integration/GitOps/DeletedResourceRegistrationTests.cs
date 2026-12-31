// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>The lists of a group read from the registration that a resource is deleted. The owner writes it there.</summary>
[Collection(IntegrationTestCollection.Global)]
public sealed class DeletedResourceRegistrationTests(
    MongoReplicaSetFixture fixture
) : SeaweedFSCommandTestBase(fixture)
{
    [Fact]
    public async Task A_deleted_SeaweedFS_has_its_deadline_in_the_group_until_it_is_restored()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        Assert.Null((await RegistrationAsync()).KeptUntilUtc);

        await DeleteInstanceAsync();
        Assert.Equal(await DeadlineAsync(), (await RegistrationAsync()).KeptUntilUtc);

        await RestoreInstanceAsync();
        Assert.Null((await RegistrationAsync()).KeptUntilUtc);

        await DeleteInstanceAsync();
        Saved(await SendAsync(new EraseSeaweedFS(Data.TenantId, Requested)));
        var erased = await RegistrationAsync();
        Assert.Equal(await DeadlineAsync(), erased.KeptUntilUtc);
        Assert.True(erased.KeptUntilUtc <= DateTime.UtcNow);

        async Task<DateTime> DeadlineAsync() => Assert
            .IsType<DeletingSeaweedFSLifecycle>((await InstanceAsync(Requested)).Lifecycle)
            .DeletionDeadlineUtc;
    }

    [Fact]
    public async Task A_deleted_Redis_has_its_deadline_in_the_group_until_it_is_restored()
    {
        var groups = RedisSnapshot()
            .Select(file => file with
            {
                Content = file.Content[(file.Content.IndexOf("---", StringComparison.Ordinal) + 4)..],
            })
            .ToArray();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(groups, commit: "groups")).Status);
        Succeeded(
            await RunAsync(
                new CreateRedis(
                    Data.TenantId,
                    Requested,
                    "redis-group",
                    new RedisStorageSpec(4, "redis-storage"),
                    [],
                    new RedisPlacementSpec(NamedCatalogTestData.ProfileName, "private-cache"))));
        Assert.Null((await RegistrationAsync()).KeptUntilUtc);

        await DeleteAsync();
        Assert.Equal(await DeadlineAsync(), (await RegistrationAsync()).KeptUntilUtc);

        // The deletion gave the memory back, so the restore needs it again.
        var quotas = Fixture.Database.GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies");
        await quotas.InsertOneAsync(
            QuotaDomainFactory.CreatePolicy(
                Data.TenantId,
                QuotaDelta.Create([new QuotaValue(RamQuota.QuotaKey, 1)]),
                DateTime.UtcNow));
        Assert.IsType<QuotaExecutionError>(
            Assert.IsType<RedisCommandError>((await RunAsync(new RestoreRedis(Data.TenantId, Requested))).Value).Value);
        Assert.Equal(await DeadlineAsync(), (await RegistrationAsync()).KeptUntilUtc);

        await quotas.DeleteManyAsync(FilterDefinition<TenantQuotaPolicy>.Empty);
        Succeeded(await RunAsync(new RestoreRedis(Data.TenantId, Requested)));
        Assert.Null((await RegistrationAsync()).KeptUntilUtc);

        await DeleteAsync();
        Succeeded(await RunAsync(new EraseRedis(Data.TenantId, Requested)));
        var erased = await RegistrationAsync();
        Assert.Equal(await DeadlineAsync(), erased.KeptUntilUtc);
        Assert.True(erased.KeptUntilUtc <= DateTime.UtcNow);

        async Task DeleteAsync() => Succeeded(await RunAsync(new DeleteRedis(Data.TenantId, Requested)));

        async Task<DateTime> DeadlineAsync() => Assert.IsType<DeletingRedisLifecycle>(
                (await RedisResources.Find(item => item.Name == Requested).SingleAsync()).Lifecycle)
            .DeletionDeadlineUtc;
    }

    private Task<ResourceRegistration> RegistrationAsync() =>
        DbContext.ResourceRegistrations.Find(item => item.DisplayName == Requested).SingleAsync();

    private async Task<RedisCommandOutcome> RunAsync(IMediatorRequest<RedisCommandOutcome> command) =>
        Assert.IsType<RedisCommandOutcome>((await SendAsync(command)).Value);

    private static void Succeeded(RedisCommandOutcome outcome) => Assert.IsType<RedisSaved>(outcome.Value);
}
