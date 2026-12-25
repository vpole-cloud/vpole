// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application;
using Pole.Features.RedisServices.Application;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.WebServices.Application;
using Pole.Mediator;
using Pole.Multitenancy.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     A connection and both its resources given by name, with the production locators and permissions. The answers are
///     the ones that <see cref="ResourceConnectionsReadScopeContractTests" /> proves for IDs.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class ResourceConnectionsByNameTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private static readonly TenantPermissionCatalog Catalog = new(ProductionFeatures.PermissionSets);
    private static readonly UserActor User = new("user", "user@example.test", IsPlatformAdministrator: false);

    private readonly string _sourceGroup = ObjectId.GenerateNewId().ToString();
    private readonly string _destinationGroup = ObjectId.GenerateNewId().ToString();
    private readonly AuthorizedNames _authorized = new();

    [Fact]
    public async Task A_connection_with_either_group_hidden_is_not_found_like_a_missing_one()
    {
        await InsertConnectionAsync("orders-cache");
        await Fixture.Database.InsertResourceConnectionAsync(
            ObjectId.GenerateNewId().ToString(),
            "foreign",
            ObjectId.GenerateNewId().ToString(),
            _sourceGroup,
            ObjectId.GenerateNewId().ToString(),
            _destinationGroup);

        foreach (var (name, visible) in new[]
                 {
                     ("orders-cache", new[] { _sourceGroup }),
                     ("orders-cache", [_destinationGroup]),
                     ("foreign", [_sourceGroup, _destinationGroup]),
                     ("missing", [_sourceGroup, _destinationGroup]),
                 })
        {
            var command = new RemoveConnection(Data.TenantId, name);

            Assert.Equal(
                new TenantResourceNotFound(
                    name,
                    new ResourceNotFoundProblem(
                        "resource-connections.not-found",
                        "Connection not found",
                        "resourceName")),
                await SendAsync(command, [.. visible.Select(group => (group, TenantRole.Owner))]));
            Assert.Throws<InvalidOperationException>(() => _authorized.IdOf(command, User));
        }
    }

    [Theory]
    [InlineData(TenantRole.Viewer, TenantRole.Owner, false)]
    [InlineData(TenantRole.Owner, TenantRole.Viewer, false)]
    [InlineData(TenantRole.Member, TenantRole.Member, true)]
    public async Task Deleting_by_name_needs_the_permission_in_both_groups(
        TenantRole sourceRole,
        TenantRole destinationRole,
        bool allowed)
    {
        var connection = await InsertConnectionAsync("orders-cache");
        var command = new RemoveConnection(Data.TenantId, "orders-cache");

        var rejection = await SendAsync(
            command,
            (_sourceGroup, sourceRole),
            (_destinationGroup, destinationRole));

        if (allowed)
        {
            Assert.Null(rejection);
            Assert.Equal(connection.Id, _authorized.IdOf(command, User));
        }
        else
        {
            Assert.Equal(
                ResourceConnectionsPermissions.Delete,
                Assert.IsType<TenantPermissionRequired>(rejection).Permission);
            Assert.Throws<InvalidOperationException>(() => _authorized.IdOf(command, User));
        }
    }

    /// <summary>A connection made before the name rule keeps its name and must stay removable.</summary>
    [Fact]
    public async Task A_connection_with_an_older_name_is_still_found()
    {
        var connection = await InsertConnectionAsync("orders-cache");
        await Fixture.Database.ResourceConnections()
            .ReplaceOneAsync(item => item.Id == connection.Id, connection with { Name = "1-orders-" });
        var command = new RemoveConnection(Data.TenantId, "1-orders-");

        Assert.Null(
            await SendAsync(command, (_sourceGroup, TenantRole.Owner), (_destinationGroup, TenantRole.Owner)));
        Assert.Equal(connection.Id, _authorized.IdOf(command, User));
    }

    [Theory]
    [InlineData(TenantRole.Viewer, TenantRole.Owner, false)]
    [InlineData(TenantRole.Owner, TenantRole.Viewer, false)]
    [InlineData(TenantRole.Member, TenantRole.Member, true)]
    public async Task Creating_needs_write_in_the_groups_of_both_named_resources(
        TenantRole sourceRole,
        TenantRole destinationRole,
        bool allowed)
    {
        var app = await Fixture.Database.InsertPreparedFunctionAppAsync(Data.TenantId, _sourceGroup, "orders");
        var redis = await InsertRedisAsync("cache");
        var command = new Connect(
            Data.TenantId,
            new ResourceReference("FunctionApp", "orders"),
            new ResourceReference("RedisService", "cache"));

        var rejection = await SendAsync(
            command,
            (_sourceGroup, sourceRole),
            (_destinationGroup, destinationRole));

        if (allowed)
        {
            Assert.Null(rejection);
            Assert.Equal(new AuthorizedResource("pole/function-app", app.Id), _authorized.ResourceOf(command, User));
            Assert.Equal(
                new AuthorizedResource("pole/redis", redis.Id),
                _authorized.TargetOf(command, command.DestinationTarget, User));
        }
        else
            Assert.Equal(
                ResourceConnectionsPermissions.Write,
                Assert.IsType<TenantPermissionRequired>(rejection).Permission);
    }

    /// <summary>The answer names the resource that is hidden, in the words of the feature that owns it.</summary>
    [Fact]
    public async Task A_hidden_source_or_destination_is_not_found_like_a_missing_one()
    {
        await DbContext.InsertWebServiceAsync(
            Data.SeedWebService(_sourceGroup, Data.TenantId, "orders", ObjectId.GenerateNewId().ToString()));
        await InsertRedisAsync("cache");
        var service = new ResourceReference("WebService", "orders");
        var redis = new ResourceReference("RedisService", "cache");
        var serviceNotFound = new ResourceNotFoundProblem(
            "web-services.not-found",
            "Web service not found",
            "resourceName");
        var redisNotFound = new ResourceNotFoundProblem(
            "redis-services.not-found",
            "Redis service not found",
            "resourceName");

        Assert.Equal(
            new TenantResourceNotFound("orders", serviceNotFound),
            await SendAsync(new Connect(Data.TenantId, service, redis), (_destinationGroup, TenantRole.Owner)));
        Assert.Equal(
            new TenantResourceNotFound("cache", redisNotFound),
            await SendAsync(new Connect(Data.TenantId, service, redis), (_sourceGroup, TenantRole.Owner)));

        (string, TenantRole)[] all = [(_sourceGroup, TenantRole.Owner), (_destinationGroup, TenantRole.Owner)];
        Assert.Equal(
            new TenantResourceNotFound("missing", serviceNotFound),
            await SendAsync(new Connect(Data.TenantId, service with { Name = "missing" }, redis), all));
        Assert.Equal(
            new TenantResourceNotFound("missing", redisNotFound),
            await SendAsync(new Connect(Data.TenantId, service, redis with { Name = "missing" }), all));
    }

    private Task<ResourceConnection> InsertConnectionAsync(string name) =>
        Fixture.Database.InsertResourceConnectionAsync(
            Data.TenantId,
            name,
            ObjectId.GenerateNewId().ToString(),
            _sourceGroup,
            ObjectId.GenerateNewId().ToString(),
            _destinationGroup);

    private Task<Pole.Features.RedisServices.Domain.Redis> InsertRedisAsync(string name) =>
        Fixture.Database.InsertRedisAsync(
            Data.TenantId,
            _destinationGroup,
            name,
            ObjectId.GenerateNewId().ToString());

    private async Task<IMediatorRejection?> SendAsync<TCommand>(
        TCommand command,
        params (string Group, TenantRole Role)[] roles)
        where TCommand : IMediatorRequest<string>
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Data.TenantId, roles.ToDictionary(item => item.Group, item => item.Role));
        var behavior = TenantAuthorizationPipeline.Create<TCommand>(
            Catalog,
            new TenantContextAccessor
            {
                Current = new TenantContext(Data.TenantId, "Tenant", null, ResourceGroupRoles.None),
            },
            new HttpContextAccessor
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([], "test")) },
            },
            access,
            registrations:
            [
                services =>
                {
                    services.AddSingleton(Fixture.Database);
                    services.AddSingleton(Fixture.Database.WebServices());
                    services.AddSingleton(Fixture.Database.FunctionApps());
                    services.AddSingleton(Fixture.Database.RedisServices());
                    services.AddWebServicesAuthorization();
                    services.AddFunctionsAuthorization();
                    services.AddRedisServicesAuthorization();
                    services.AddResourceConnectionsFeature();
                },
            ],
            authorizedNames: _authorized);
        var result = await behavior.Handle(
            command,
            () => Task.FromResult<MediatorResult<string>>("handled"),
            CancellationToken.None);
        return result switch
        {
            string => null,
            PipelineRejected rejected => rejected.Reason,
        };
    }

    [RequiresTenantPermission("pole/resource-connections.delete")]
    private sealed record RemoveConnection(
        string TenantId,
        string ResourceName
    ) : IMediatorRequest<string>, ITenantResourceByNameOperation<ResourceConnection>;

    [RequiresTenantPermission("pole/resource-connections.write")]
    private sealed record Connect(
        string TenantId,
        ResourceReference Source,
        ResourceReference Destination
    ) : IMediatorRequest<string>, ITenantResourceByKindOperation, ITenantMultiResourceOperation
    {
        public ResourceTarget DestinationTarget =>
            ResourceTarget.ByKind(Destination, ResourceConnectionsPermissions.Write, "destination.kind");

        ResourceReference ITenantResourceByKindOperation.PrimaryResource => Source;
        string ITenantResourceByKindOperation.PrimaryResourceKindField => "source.kind";
        IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => [DestinationTarget];
    }
}
