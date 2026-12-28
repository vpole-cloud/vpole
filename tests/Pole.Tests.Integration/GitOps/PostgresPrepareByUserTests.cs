// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Application.Creation;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A user may send the first phase of a declaration too. Then the IDs in the command are only the user's claim, and
///     the group and the Secret are the ones the production authorization checked.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class PostgresPrepareByUserTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    private ResourceGroup _own = null!;
    private ResourceGroup _other = null!;
    private ResourceGroup _hidden = null!;
    private Secret _ownSecret = null!;

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.Remove(services.Single(item => item.ImplementationType == typeof(FakeAuthBehaviour<,>)));
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(TenantAuthorizationBehavior<,>));
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await SeedPostgresPlanningCatalog();
        _own = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("own"));
        _other = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("other"));
        _hidden = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("hidden"));
        _ownSecret = await CreateSecretAsync(_own, "own-password");
        await CreateSecretAsync(_hidden, "hidden-password");
    }

    [Fact]
    public async Task The_cluster_gets_the_authorized_group_and_Secret_and_never_the_scope_of_another_group()
    {
        // The command names the user's own group and carries the ID of the other one.
        var foreignScope = await SendAsync(Command(_own, _other.Id, _other.DefaultIsolationScopeId));

        Assert.IsType<ResourcePlacementUnavailable>(
            Assert.IsType<CreatePostgresClusterError.CreateDeployment>(
                    Assert.IsType<PostgresCommandError.Creation>(
                            Assert.IsType<PostgresCommandOutcome.PostgresCommandRefused>(foreignScope.Value).Item)
                        .Item)
                .Item.Value);
        Assert.Empty(await ClustersAsync());

        var ownScope = await SendAsync(Command(_own, _other.Id, _own.DefaultIsolationScopeId));

        Assert.IsType<PostgresCommandOutcome.PostgresCommandSaved>(ownScope.Value);
        var cluster = Assert.Single(await ClustersAsync());
        Assert.Equal(_own.Id, cluster.ResourceGroupId);
        Assert.Equal(
            _ownSecret.Id,
            Assert.IsType<PreparedPostgresProvisioning>(cluster.Provisioning).Bootstrap.SourceSecretId);
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == cluster.Id).SingleAsync();
        Assert.Equal((_own.Id, _own.DefaultIsolationScopeId), (placement.ResourceGroupId, placement.IsolationScopeId));
    }

    [Fact]
    public async Task A_group_the_user_may_only_read_is_refused()
    {
        var result = await SendAsync(Command(_other, _own.Id, _own.DefaultIsolationScopeId));

        Assert.IsType<TenantPermissionRequired>(Assert.IsType<PipelineRejected>(result.Value).Reason);
        Assert.Empty(await ClustersAsync());
    }

    [Fact]
    public async Task A_Secret_the_user_may_not_read_looks_missing()
    {
        var hidden = Assert.IsType<PipelineRejected>(
                (await SendAsync(Command(_own, _own.Id, _own.DefaultIsolationScopeId, "hidden-password"))).Value)
            .Reason;
        var missing = Assert.IsType<PipelineRejected>(
                (await SendAsync(Command(_own, _own.Id, _own.DefaultIsolationScopeId, "missing-password"))).Value)
            .Reason;

        Assert.Equal(
            missing.ToString(),
            hidden.ToString()!.Replace("hidden-password", "missing-password", StringComparison.Ordinal));
        Assert.Empty(await ClustersAsync());
    }

    private PreparePostgres Command(
        ResourceGroup named,
        string groupId,
        string scopeId,
        string secret = "own-password") => new(
        Data.TenantId,
        "database",
        named.Name,
        16,
        new PostgresDesiredCapacity(1, 4, PostgresReplicationMode.Asynchronous),
        new PostgresBootstrapReference(secret, "password"),
        new AcceptedPostgresReferences(
            Id(),
            groupId,
            scopeId,
            TestData.DefaultDeploymentTargetId,
            TestData.DefaultComputeProfileId,
            NamedCatalogTestData.PostgresStorageProfileId,
            Id()));

    /// <summary>Sends the command as a user with a role in their own group, and a reader of one more.</summary>
    private async Task<MediatorResult<PostgresCommandOutcome>> SendAsync(PreparePostgres command)
    {
        await using var request = Services.CreateAsyncScope();
        request.ServiceProvider
            .GetRequiredService<ActorContext>()
            .Establish(new UserActor(Data.User.UserId, Data.User.Email, IsPlatformAdministrator: false));
        request.ServiceProvider.GetRequiredService<ITenantContextAccessor>().Current = new TenantContext(
            Data.TenantId,
            "Test tenant",
            null,
            new ResourceGroupRoles(
            [
                new KeyValuePair<string, TenantRole>(_own.Id, TenantRole.Member),
                new KeyValuePair<string, TenantRole>(_other.Id, TenantRole.Viewer),
            ]));
        return await request.ServiceProvider.GetRequiredService<IMediator>().Send(command, CancellationToken.None);
    }

    private async Task<Secret> CreateSecretAsync(ResourceGroup group, string name) => Assert.IsType<Secret>(
        await new SecretUserCommands(Services, Data.User).CreateAsync(
            Data.TenantId,
            group.Id,
            group.DefaultIsolationScopeId,
            name,
            new Dictionary<string, string> { ["password"] = "initial-value" }));

    private Task<List<PostgresCluster>> ClustersAsync() =>
        PostgresResources.Find(item => item.TenantId == Data.TenantId).ToListAsync();
}
