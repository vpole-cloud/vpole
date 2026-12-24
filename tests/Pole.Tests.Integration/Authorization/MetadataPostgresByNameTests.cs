// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Application;
using Pole.Features.Postgres.Contracts;
using Pole.Features.Postgres.Domain;
using Pole.Mediator;
using Pole.Multitenancy.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     A command that names an existing metadata Postgres writes that cluster, so the caller needs
///     <c>pole/postgres.write</c> in the cluster's group. The locator, the permissions and the claim are the production ones.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class MetadataPostgresByNameTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const string PostgresWrite = "pole/postgres.write";

    private static readonly TenantPermissionCatalog Catalog = new(ProductionFeatures.PermissionSets);
    private static readonly UserActor User = new("user", "user@example.test", IsPlatformAdministrator: false);

    private readonly string _instanceGroup = ObjectId.GenerateNewId().ToString();
    private readonly string _clusterGroup = ObjectId.GenerateNewId().ToString();
    private readonly AuthorizedNames _authorized = new();

    [Theory]
    [InlineData(TenantRole.Viewer, false)]
    [InlineData(TenantRole.Member, true)]
    [InlineData(TenantRole.Admin, true)]
    [InlineData(TenantRole.Owner, true)]
    public async Task The_role_in_the_group_of_the_cluster_decides(TenantRole role, bool allowed)
    {
        var cluster = await DbContext.InsertPostgresClusterAsync(Data.TenantId, _clusterGroup, "metadata");
        var command = Command("metadata");

        var rejection = await SendAsync(command, (_instanceGroup, TenantRole.Owner), (_clusterGroup, role));

        if (allowed)
        {
            Assert.Null(rejection);
            Assert.Equal(cluster.Id, _authorized.TargetIdOf(command, command.Postgres, User));
        }
        else
        {
            Assert.Equal(PostgresWrite, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
            AssertNotAuthorized(command);
        }
    }

    [Fact]
    public async Task A_hidden_cluster_and_a_missing_one_get_the_same_not_found()
    {
        await DbContext.InsertPostgresClusterAsync(Data.TenantId, _clusterGroup, "hidden");
        await DbContext.InsertPostgresClusterAsync(ObjectId.GenerateNewId().ToString(), _clusterGroup, "foreign");

        foreach (var name in new[] { "hidden", "foreign", "missing" })
        {
            var command = Command(name);

            Assert.Equal(
                new TenantResourceNotFound(
                    name,
                    new ResourceNotFoundProblem("postgres.not-found", "PostgreSQL cluster not found", "resourceName")),
                await SendAsync(command, (_instanceGroup, TenantRole.Owner)));
            AssertNotAuthorized(command);
        }
    }

    /// <summary>The name moves to a cluster in a hidden group after the check: the claim must not follow it.</summary>
    [Fact]
    public async Task A_name_reused_in_another_group_after_the_check_does_not_redirect_the_claim()
    {
        (string, TenantRole)[] roles = [(_instanceGroup, TenantRole.Owner), (_clusterGroup, TenantRole.Owner)];
        var authorized = await DbContext.InsertPostgresClusterAsync(Data.TenantId, _clusterGroup, "metadata");
        var command = Command("metadata");
        Assert.Null(await SendAsync(command, roles));

        var clusters = Fixture.Database.PostgresClusters();
        await clusters.DeleteOneAsync(item => item.Id == authorized.Id);
        var successor = await DbContext.InsertPostgresClusterAsync(
            Data.TenantId,
            ObjectId.GenerateNewId().ToString(),
            "metadata");

        var claimedId = _authorized.TargetIdOf(command, command.Postgres, User);
        Assert.Equal(authorized.Id, claimedId);
        Assert.IsType<PostgresManagedDatabaseUnavailable>(await ClaimAsync(claimedId!));
        // A claim that followed the name would reach the successor, which gives another answer.
        Assert.IsType<PostgresManagedDatabaseIneligible>(await ClaimAsync(successor.Id));
        Assert.IsType<TenantResourceNotFound>(await SendAsync(Command("metadata"), roles));
    }

    private async Task<object?> ClaimAsync(string clusterId)
    {
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var claimed = await Services.GetRequiredService<ClaimPostgresManagedDatabase>()(
            new ClaimPostgresManagedDatabaseRequest(
                Data.TenantId,
                clusterId,
                new PostgresManagedDatabaseOwner("pole/seaweedfs", ObjectId.GenerateNewId().ToString()),
                new PostgresManagedDatabasePlacement(
                    ObjectId.GenerateNewId().ToString(),
                    ObjectId.GenerateNewId().ToString(),
                    TestData.DefaultDeploymentTargetId),
                "filer"),
            session,
            default);
        await session.AbortTransactionAsync();
        return claimed.Value;
    }

    private void AssertNotAuthorized(CreateWithMetadataPostgres command) =>
        Assert.Throws<InvalidOperationException>(() => _authorized.TargetIdOf(command, command.Postgres, User));

    private CreateWithMetadataPostgres Command(string postgresName) => new(Data.TenantId, _instanceGroup, postgresName);

    private async Task<IMediatorRejection?> SendAsync(
        CreateWithMetadataPostgres command,
        params (string Group, TenantRole Role)[] roles)
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Data.TenantId, roles.ToDictionary(item => item.Group, item => item.Role));
        var behavior = TenantAuthorizationPipeline.Create<CreateWithMetadataPostgres>(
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
                    services.AddSingleton(Fixture.Database.PostgresClusters());
                    services.AddPostgresAuthorization();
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

    /// <summary>Declares its targets the way a creation of an instance on an existing cluster does.</summary>
    [RequiresTenantPermission("pole/seaweedfs.write")]
    private sealed record CreateWithMetadataPostgres(
        string TenantId,
        string ResourceGroupId,
        string PostgresName
    ) : IMediatorRequest<string>, ITenantResourceGroupTarget, ITenantMultiResourceOperation
    {
        public ResourceTarget Postgres =>
            ResourceTarget.KnownByName(PostgresResourceType.Id.Value, PostgresName, ResourceAccess.Write);

        IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => [Postgres];
    }
}
