// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A user may send the first phase of a declaration too. Then the IDs in the command are only the user's claim, and
///     the group is the one the production authorization checked.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class RedisPrepareByUserTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    private ResourceGroup _own = null!;
    private ResourceGroup _other = null!;

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.Remove(services.Single(item => item.ImplementationType == typeof(FakeAuthBehaviour<,>)));
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(TenantAuthorizationBehavior<,>));
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _own = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("own"));
        _other = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("other"));
    }

    [Fact]
    public async Task The_service_gets_the_authorized_group_and_never_the_scope_of_another_one()
    {
        // The command names the user's own group and carries the ID of the other one.
        var foreignScope = await SendAsync(Command(_own, _other.Id, _other.DefaultIsolationScopeId));

        Assert.IsType<ResourcePlacementUnavailable>(
            Assert.IsType<CreateResourceDeploymentError>(
                    Assert.IsType<RedisCommandError>(Assert.IsType<RedisCommandOutcome>(foreignScope.Value).Value)
                        .Value)
                .Value);
        Assert.Empty(await ServicesAsync());

        var ownScope = await SendAsync(Command(_own, _other.Id, _own.DefaultIsolationScopeId));

        Assert.IsType<RedisSaved>(Assert.IsType<RedisCommandOutcome>(ownScope.Value).Value);
        var redis = Assert.Single(await ServicesAsync());
        Assert.Equal(_own.Id, redis.ResourceGroupId);
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == redis.Id).SingleAsync();
        Assert.Equal((_own.Id, _own.DefaultIsolationScopeId), (placement.ResourceGroupId, placement.IsolationScopeId));
    }

    [Fact]
    public async Task A_group_the_user_may_only_read_is_refused()
    {
        var result = await SendAsync(Command(_other, _own.Id, _own.DefaultIsolationScopeId));

        Assert.IsType<TenantPermissionRequired>(Assert.IsType<PipelineRejected>(result.Value).Reason);
        Assert.Empty(await ServicesAsync());
    }

    private PrepareRedis Command(
        ResourceGroup named,
        string groupId,
        string scopeId) => new(
        Data.TenantId,
        "cache",
        named.Name,
        4,
        [],
        new AcceptedRedisReferences(
            Id(),
            groupId,
            scopeId,
            TestData.DefaultDeploymentTargetId,
            TestData.DefaultComputeProfileId,
            NamedCatalogTestData.RedisStorageProfileId));

    /// <summary>Sends the command as a user who may read the whole tenant and change only their own group.</summary>
    private async Task<MediatorResult<RedisCommandOutcome>> SendAsync(PrepareRedis command)
    {
        await using var request = Services.CreateAsyncScope();
        request.ServiceProvider
            .GetRequiredService<ActorContext>()
            .Establish(new UserActor(Data.User.UserId, Data.User.Email, IsPlatformAdministrator: false));
        request.ServiceProvider.GetRequiredService<ITenantContextAccessor>().Current = new TenantContext(
            Data.TenantId,
            "Test tenant",
            TenantRole.Viewer,
            new ResourceGroupRoles([new KeyValuePair<string, TenantRole>(_own.Id, TenantRole.Member)]));
        return await request.ServiceProvider.GetRequiredService<IMediator>().Send(command, CancellationToken.None);
    }

    private Task<List<Redis>> ServicesAsync() =>
        RedisResources.Find(item => item.TenantId == Data.TenantId).ToListAsync();
}
