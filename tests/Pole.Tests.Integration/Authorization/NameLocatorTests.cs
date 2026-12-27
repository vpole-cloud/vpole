// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Domain;
using Pole.Features.Functions.Domain;
using Pole.Features.RedisServices.Domain;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Secrets.Domain;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>The production locators find a named resource only in the caller's tenant and read scope.</summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class NameLocatorTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private static readonly string OtherTenant = ObjectId.GenerateNewId().ToString();
    private static readonly string StorageProfile = ObjectId.GenerateNewId().ToString();

    [Fact]
    public async Task A_redis_service_is_found_by_name_within_the_read_scope()
    {
        var group = ObjectId.GenerateNewId().ToString();
        var otherGroup = ObjectId.GenerateNewId().ToString();
        var redis = await Fixture.Database.InsertRedisAsync(Data.TenantId, group, "cache", StorageProfile);
        await Fixture.Database.InsertRedisAsync(OtherTenant, group, "foreign", StorageProfile);
        var located = new LocatedResource(redis.Id, group);

        Assert.Equal(located, await FindRedisAsync(TenantReadScope.AllGroups(Data.TenantId), "cache"));
        Assert.Equal(located, await FindRedisAsync(Selected(group), "cache"));
        Assert.Null(await FindRedisAsync(Selected(otherGroup), "cache"));
        Assert.Null(await FindRedisAsync(Selected(), "cache"));
        Assert.Null(await FindRedisAsync(TenantReadScope.AllGroups(Data.TenantId), "foreign"));
        Assert.Null(await FindRedisAsync(TenantReadScope.AllGroups(Data.TenantId), "missing"));
    }

    [Fact]
    public async Task A_name_reused_in_a_hidden_group_is_not_found()
    {
        var group = ObjectId.GenerateNewId().ToString();
        var otherGroup = ObjectId.GenerateNewId().ToString();
        var first = await Fixture.Database.InsertRedisAsync(Data.TenantId, group, "moved", StorageProfile);
        Assert.Equal(first.Id, (await FindRedisAsync(Selected(group), "moved"))?.ResourceId);

        await Fixture.Database.RedisServices().DeleteOneAsync(item => item.Id == first.Id);
        var second = await Fixture.Database.InsertRedisAsync(Data.TenantId, otherGroup, "moved", StorageProfile);

        Assert.Null(await FindRedisAsync(Selected(group), "moved"));
        Assert.Equal(
            new LocatedResource(second.Id, otherGroup),
            await FindRedisAsync(Selected(group, otherGroup), "moved"));
    }

    [Fact]
    public async Task A_postgres_cluster_is_found_by_name_within_the_read_scope()
    {
        var group = ObjectId.GenerateNewId().ToString();
        var otherGroup = ObjectId.GenerateNewId().ToString();
        var cluster = await DbContext.InsertPostgresClusterAsync(Data.TenantId, group, "metadata");
        await DbContext.InsertPostgresClusterAsync(OtherTenant, group, "foreign");
        var located = new LocatedResource(cluster.Id, group);

        Assert.Equal(located, await FindPostgresAsync(TenantReadScope.AllGroups(Data.TenantId), "metadata"));
        Assert.Equal(located, await FindPostgresAsync(Selected(group), "metadata"));
        Assert.Null(await FindPostgresAsync(Selected(otherGroup), "metadata"));
        Assert.Null(await FindPostgresAsync(Selected(), "metadata"));
        Assert.Null(await FindPostgresAsync(TenantReadScope.AllGroups(Data.TenantId), "foreign"));
        Assert.Null(await FindPostgresAsync(TenantReadScope.AllGroups(Data.TenantId), "missing"));
    }

    [Fact]
    public async Task A_seaweedfs_instance_is_found_by_name_until_its_purge_releases_the_name()
    {
        var group = ObjectId.GenerateNewId().ToString();
        var otherGroup = ObjectId.GenerateNewId().ToString();
        var (service, _) = await Fixture.Database.InsertSeaweedFSAsync(Data.TenantId, group, "media");
        await Fixture.Database.InsertSeaweedFSAsync(OtherTenant, group, "foreign");
        var located = new LocatedResource(service.Id, group);

        Assert.Equal(located, await FindSeaweedFSAsync(TenantReadScope.AllGroups(Data.TenantId), "media"));
        Assert.Equal(located, await FindSeaweedFSAsync(Selected(group), "media"));
        Assert.Null(await FindSeaweedFSAsync(Selected(otherGroup), "media"));
        Assert.Null(await FindSeaweedFSAsync(Selected(), "media"));
        Assert.Null(await FindSeaweedFSAsync(TenantReadScope.AllGroups(Data.TenantId), "foreign"));
        Assert.Null(await FindSeaweedFSAsync(TenantReadScope.AllGroups(Data.TenantId), "missing"));

        var now = DateTime.UtcNow;
        var deleting = service.BeginDeletion(now, TimeSpan.FromDays(7));
        await StoreAsync(deleting);
        Assert.Equal(located, await FindSeaweedFSAsync(Selected(group), "media"));

        await StoreAsync(deleting.BeginPurge().Tombstone(now));
        Assert.Null(await FindSeaweedFSAsync(Selected(group), "media"));
        var (successor, _) = await Fixture.Database.InsertSeaweedFSAsync(Data.TenantId, otherGroup, "media");
        Assert.Null(await FindSeaweedFSAsync(Selected(group), "media"));
        Assert.Equal(
            new LocatedResource(successor.Id, otherGroup),
            await FindSeaweedFSAsync(Selected(group, otherGroup), "media"));
    }

    /// <summary>Web service names are unique without regard to case, and Git finds them the same way.</summary>
    [Fact]
    public async Task A_web_service_is_found_by_name_without_regard_to_case()
    {
        var group = ObjectId.GenerateNewId().ToString();
        var otherGroup = ObjectId.GenerateNewId().ToString();
        var service = await DbContext.InsertWebServiceAsync(
            Data.SeedWebService(group, Data.TenantId, "orders-api", ObjectId.GenerateNewId().ToString()));
        await DbContext.InsertWebServiceAsync(
            Data.SeedWebService(group, OtherTenant, "foreign", ObjectId.GenerateNewId().ToString()));
        var located = new LocatedResource(service.Id, group);

        Assert.Equal(located, await FindAsync<WebService>(TenantReadScope.AllGroups(Data.TenantId), "Orders-API"));
        Assert.Equal(located, await FindAsync<WebService>(Selected(group), "orders-api"));
        Assert.Null(await FindAsync<WebService>(Selected(group), "orders.api"));
        Assert.Null(await FindAsync<WebService>(Selected(group), "orders"));
        Assert.Null(await FindAsync<WebService>(Selected(otherGroup), "orders-api"));
        Assert.Null(await FindAsync<WebService>(Selected(), "orders-api"));
        Assert.Null(await FindAsync<WebService>(TenantReadScope.AllGroups(Data.TenantId), "foreign"));
    }

    [Fact]
    public async Task A_function_app_is_found_by_name_within_the_read_scope()
    {
        var group = ObjectId.GenerateNewId().ToString();
        var otherGroup = ObjectId.GenerateNewId().ToString();
        var app = await Fixture.Database.InsertPreparedFunctionAppAsync(Data.TenantId, group, "resize");
        await Fixture.Database.InsertPreparedFunctionAppAsync(OtherTenant, group, "foreign");
        var located = new LocatedResource(app.Id, group);

        Assert.Equal(located, await FindAsync<FunctionApp>(TenantReadScope.AllGroups(Data.TenantId), "resize"));
        Assert.Equal(located, await FindAsync<FunctionApp>(Selected(group), "resize"));
        Assert.Null(await FindAsync<FunctionApp>(Selected(otherGroup), "resize"));
        Assert.Null(await FindAsync<FunctionApp>(Selected(), "resize"));
        Assert.Null(await FindAsync<FunctionApp>(TenantReadScope.AllGroups(Data.TenantId), "foreign"));
        Assert.Null(await FindAsync<FunctionApp>(TenantReadScope.AllGroups(Data.TenantId), "missing"));
    }

    /// <summary>Secret names are unique without regard to case, and Git finds them the same way.</summary>
    [Fact]
    public async Task A_secret_is_found_by_name_within_the_read_scope()
    {
        var group = ObjectId.GenerateNewId().ToString();
        var otherGroup = ObjectId.GenerateNewId().ToString();
        var secret = await InsertSecretAsync(Data.TenantId, group, "database");
        var older = await InsertSecretAsync(Data.TenantId, group, "Mailer");
        await InsertSecretAsync(OtherTenant, group, "foreign");
        var located = new LocatedResource(secret.Id, group);

        Assert.Equal(located, await FindAsync<Secret>(TenantReadScope.AllGroups(Data.TenantId), "database"));
        Assert.Equal(located, await FindAsync<Secret>(Selected(group), "database"));
        foreach (var name in new[] { "mailer", "Mailer" })
            Assert.Equal(new LocatedResource(older.Id, group), await FindAsync<Secret>(Selected(group), name));
        Assert.Null(await FindAsync<Secret>(Selected(otherGroup), "database"));
        Assert.Null(await FindAsync<Secret>(Selected(), "database"));
        Assert.Null(await FindAsync<Secret>(TenantReadScope.AllGroups(Data.TenantId), "foreign"));
        Assert.Null(await FindAsync<Secret>(TenantReadScope.AllGroups(Data.TenantId), "missing"));
    }

    [Fact]
    public async Task A_backup_destination_is_found_by_name_within_the_read_scope()
    {
        var group = ObjectId.GenerateNewId().ToString();
        var otherGroup = ObjectId.GenerateNewId().ToString();
        var destination = await DbContext.InsertBackupDestinationAsync(Data.TenantId, group, "archives");
        await DbContext.InsertBackupDestinationAsync(OtherTenant, group, "foreign");
        var located = new LocatedResource(destination.Id, group);

        Assert.Equal(located, await FindAsync<BackupDestination>(TenantReadScope.AllGroups(Data.TenantId), "archives"));
        Assert.Equal(located, await FindAsync<BackupDestination>(Selected(group), "archives"));
        Assert.Null(await FindAsync<BackupDestination>(Selected(otherGroup), "archives"));
        Assert.Null(await FindAsync<BackupDestination>(Selected(), "archives"));
        Assert.Null(await FindAsync<BackupDestination>(TenantReadScope.AllGroups(Data.TenantId), "foreign"));
        Assert.Null(await FindAsync<BackupDestination>(TenantReadScope.AllGroups(Data.TenantId), "missing"));
    }

    [Fact]
    public async Task A_backup_policy_is_found_by_name_also_while_it_stops()
    {
        var group = ObjectId.GenerateNewId().ToString();
        var otherGroup = ObjectId.GenerateNewId().ToString();
        var policy = await InsertBackupPolicyAsync(Data.TenantId, group, "nightly");
        await InsertBackupPolicyAsync(OtherTenant, group, "foreign");
        var located = new LocatedResource(policy.Id, group);

        Assert.Equal(located, await FindAsync<BackupPolicy>(TenantReadScope.AllGroups(Data.TenantId), "nightly"));
        Assert.Equal(located, await FindAsync<BackupPolicy>(Selected(group), "nightly"));
        Assert.Null(await FindAsync<BackupPolicy>(Selected(otherGroup), "nightly"));
        Assert.Null(await FindAsync<BackupPolicy>(Selected(), "nightly"));
        Assert.Null(await FindAsync<BackupPolicy>(TenantReadScope.AllGroups(Data.TenantId), "foreign"));
        Assert.Null(await FindAsync<BackupPolicy>(TenantReadScope.AllGroups(Data.TenantId), "missing"));

        await Fixture.Database
            .BackupPolicies()
            .ReplaceOneAsync(
                item => item.Id == policy.Id,
                policy.BeginStopping(policy.Dispatch.Origin, DateTime.UtcNow));
        Assert.Equal(located, await FindAsync<BackupPolicy>(Selected(group), "nightly"));
    }

    private async Task<BackupPolicy> InsertBackupPolicyAsync(
        string tenant,
        string group,
        string name)
    {
        var policy = BackupPolicyFactory.Create(
            ObjectId.GenerateNewId().ToString(),
            tenant,
            group,
            name,
            "pole/postgresql",
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            "0 2 * * *",
            false,
            30,
            new("origin-trace", "origin-correlation"),
            DateTime.UtcNow);
        await Fixture.Database.BackupPolicies().InsertOneAsync(policy);
        return policy;
    }

    private async Task<Secret> InsertSecretAsync(
        string tenant,
        string group,
        string name)
    {
        var secret = SecretFactory.CreateMetadata(
            ObjectId.GenerateNewId().ToString(),
            tenant,
            group,
            ObjectId.GenerateNewId().ToString(),
            name,
            "tests",
            ["password"],
            DateTime.UtcNow);
        await Fixture.Database.GetCollection<Secret>("Secrets").InsertOneAsync(secret);
        return secret;
    }

    private Task<LocatedResource?> FindAsync<TResource>(TenantReadScope scope, string name) => FindAsync(
        ProductionFeatures.Locators.Find(typeof(TResource)),
        scope,
        name);

    private Task StoreAsync(SeaweedFSService service) =>
        Fixture.Database.SeaweedFSServices().ReplaceOneAsync(item => item.Id == service.Id, service);

    [Fact]
    public async Task A_group_is_found_by_name_like_in_a_declaration()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("Shop.EU"));
        var located = new LocatedResource(group.Id, group.Id);

        Assert.Equal(located, await FindGroupAsync(Selected(group.Id), "Shop.EU"));
        Assert.Equal(located, await FindGroupAsync(Selected(group.Id), "shop.eu"));
        Assert.Null(await FindGroupAsync(Selected(group.Id), "ShopxEU"));
        Assert.Null(await FindGroupAsync(Selected(group.Id), "Shop"));
        Assert.Null(await FindGroupAsync(Selected(ObjectId.GenerateNewId().ToString()), "Shop.EU"));
        Assert.Null(await FindGroupAsync(TenantReadScope.AllGroups(OtherTenant), "Shop.EU"));
    }

    private TenantReadScope Selected(params string[] groups) => TenantReadScope.SelectedGroups(Data.TenantId, groups);

    private Task<LocatedResource?> FindRedisAsync(TenantReadScope scope, string name) => FindAsync(
        ProductionFeatures.Locators.Find(typeof(Redis)),
        scope,
        name);

    private Task<LocatedResource?> FindPostgresAsync(TenantReadScope scope, string name) => FindAsync(
        ProductionFeatures.Locators.Find(typeof(PostgresCluster)),
        scope,
        name);

    private Task<LocatedResource?> FindSeaweedFSAsync(TenantReadScope scope, string name) => FindAsync(
        ProductionFeatures.Locators.Find(typeof(SeaweedFSService)),
        scope,
        name);

    private Task<LocatedResource?> FindGroupAsync(TenantReadScope scope, string name) => FindAsync(
        ProductionFeatures.Locators.ResourceGroup,
        scope,
        name);

    private Task<LocatedResource?> FindAsync(
        ResourceGroupLocatorRegistration? registration,
        TenantReadScope scope,
        string name)
    {
        var locate = registration?.LocateByName;
        Assert.NotNull(locate);
        return locate(Services, scope, name, default);
    }
}
