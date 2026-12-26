// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Application;
using Pole.Features.SeaweedFS.Application;
using Pole.Features.SeaweedFS.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     SeaweedFS instances are the group-owned roots; bucket routes target the parent instance, so a hidden instance
///     hides its buckets and a bucket action needs the permission in the instance's group.
/// </summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class SeaweedFSReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ResourceGroupReadScopeContractTestBase(fixture)
{
    private const string Route = "/api/v1/seaweedfs";
    private const string StaleRevision = "99";
    private readonly Dictionary<string, string> bucketOf = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> nameOf = new(StringComparer.Ordinal);

    protected override string CollectionRoute => Route;

    protected override string ResourceNotFoundCode => "seaweedfs.not-found";

    protected override bool CreatesByGroupName => true;

    protected override async Task<string> SeedResourceAsync(
        string tenantId,
        string resourceGroupId,
        string name)
    {
        var (service, bucket) = await Fixture.Database.InsertSeaweedFSAsync(tenantId, resourceGroupId, name);
        bucketOf[service.Id] = bucket.Id;
        nameOf[service.Id] = service.Name;
        return service.Id;
    }

    protected override Task<long> CountResourcesAsync(string tenantId) => Fixture.Database
        .SeaweedFSServices()
        .CountDocumentsAsync(service => service.TenantId == tenantId);

    protected override IEnumerable<string> ReadRoutes(string resourceId) =>
        [$"{Route}/{resourceId}", $"{Route}/{resourceId}/buckets"];

    protected override async Task<string> StoredStateAsync(string tenantId, string resourceId)
    {
        var service = await Fixture.Database
            .SeaweedFSServices()
            .Find(item => item.TenantId == tenantId && item.Id == resourceId)
            .SingleAsync();
        var buckets = await Fixture.Database
            .SeaweedFSBuckets()
            .Find(item => item.TenantId == tenantId && item.SeaweedFSId == resourceId)
            .ToListAsync();
        return $"revision={service.Revision};lifecycle={service.Lifecycle.GetType().Name};" +
            $"tags={string.Join(',', service.Tags.Order())};buckets=" + string.Join(
                ',',
                buckets.Select(bucket => $"{bucket.Id}@{bucket.Revision}:{bucket.Lifecycle.GetType().Name}"));
    }

    protected override IEnumerable<GuardedAction> Writes(string resourceId)
    {
        var bucket = $"{Route}/{resourceId}/buckets/{bucketOf[resourceId]}";
        return
        [
            ProbeWrite(resourceId),
            new GuardedAction(
                "delete",
                "DELETE",
                $"{Route}/{nameOf[resourceId]}",
                SeaweedFSPermissions.Delete,
                TenantRole.Member),
            new GuardedAction(
                "read the connections of a deletion",
                "GET",
                $"{Route}/{nameOf[resourceId]}/deletion",
                SeaweedFSPermissions.Delete,
                TenantRole.Member),
            new GuardedAction(
                "restore",
                "POST",
                $"{Route}/{nameOf[resourceId]}/restore",
                SeaweedFSPermissions.Write,
                TenantRole.Member),
            new GuardedAction(
                "reveal administrator credentials",
                "GET",
                $"{Route}/{resourceId}/credentials",
                SeaweedFSPermissions.CredentialsRead,
                TenantRole.Admin),
            new GuardedAction(
                "create bucket",
                "POST",
                $"{Route}/{resourceId}/buckets",
                SeaweedFSPermissions.Write,
                TenantRole.Member,
                new { name = "scoped-bucket" }),
            new GuardedAction(
                "delete bucket",
                "DELETE",
                $"{bucket}?expectedRevision={StaleRevision}",
                SeaweedFSPermissions.Delete,
                TenantRole.Member),
            new GuardedAction(
                "restore bucket",
                "POST",
                $"{bucket}/restore",
                SeaweedFSPermissions.Write,
                TenantRole.Member,
                new { expectedRevision = 99 }),
            new GuardedAction(
                "reveal bucket credentials",
                "GET",
                $"{bucket}/credentials",
                SeaweedFSPermissions.CredentialsRead,
                TenantRole.Admin),
            new GuardedAction(
                "rotate bucket credentials",
                "POST",
                $"{bucket}/rotate-credentials",
                SeaweedFSPermissions.CredentialsRotate,
                TenantRole.Admin,
                new { expectedRevision = 99 }),
        ];
    }

    // The seeded instance has no placement, so an authorized tag update is a 409 and changes nothing.
    protected override GuardedAction ProbeWrite(string resourceId) => new(
        "update",
        "PUT",
        $"{Route}/{nameOf[resourceId]}",
        SeaweedFSPermissions.Write,
        TenantRole.Member,
        new { tags = new[] { "probe" } });

    protected override GuardedAction Create(string resourceGroupId) => CreateWith(resourceGroupId, null);

    /// <summary>The pipeline rejects a bucket route on a hidden instance before the handler looks for the bucket.</summary>
    [Fact]
    public async Task Bucket_routes_on_a_hidden_instance_answer_with_the_instance_not_found()
    {
        GroupAccess.Select(Data.TenantId, VisibleA.Id);

        foreach (var id in IdsIn(Hidden.Id))
        foreach (var write in Writes(id).Where(write => write.Route.Contains("/buckets", StringComparison.Ordinal)))
        {
            var body = await AssertNotFoundAsync(new HttpMethod(write.Method), write.Route, write.Body);
            Assert.Contains(ResourceNotFoundCode, body);
            Assert.Contains($"\"seaweedFSId\":\"{id}\"", body);
        }
    }

    [Fact]
    public async Task The_capacity_estimate_needs_the_read_permission_in_some_group()
    {
        const string capacity = $"{Route}/capacity?mode=SingleNode&sizeGb=10";

        GroupAccess.Select(Data.TenantId);
        using (var forbidden = await Client.GetAsync(capacity))
        {
            var body = await forbidden.Content.ReadAsStringAsync();
            Assert.True(forbidden.StatusCode == HttpStatusCode.Forbidden, $"{forbidden.StatusCode} {body}");
            Assert.Contains(SeaweedFSPermissions.Read, body);
        }

        GroupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [VisibleC.Id] = TenantRole.Viewer });
        using var allowed = await Client.GetAsync(capacity);
        Assert.True(
            allowed.StatusCode == HttpStatusCode.OK,
            $"{allowed.StatusCode} {await allowed.Content.ReadAsStringAsync()}");
    }

    [Fact]
    public async Task Creating_on_metadata_Postgres_in_a_hidden_group_is_the_postgres_not_found()
    {
        GroupAccess.Select(Data.TenantId, VisibleA.Id);
        var cluster = await Fixture.DbContext.InsertPostgresClusterAsync(Data.TenantId, Hidden.Id, "hidden-metadata");
        var before = await CountResourcesAsync(Data.TenantId);

        var create = CreateWith(VisibleA.Id, cluster.Name);
        var body = await AssertNotFoundAsync(HttpMethod.Post, create.Route, create.Body);

        Assert.Contains("postgres.not-found", body);
        Assert.Equal(before, await CountResourcesAsync(Data.TenantId));
    }

    [Fact]
    public async Task Creating_on_metadata_Postgres_needs_write_access_to_the_cluster_in_its_group()
    {
        GroupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole>
                { [VisibleA.Id] = TenantRole.Member, [VisibleC.Id] = TenantRole.Viewer });
        var cluster = await Fixture.DbContext.InsertPostgresClusterAsync(Data.TenantId, VisibleC.Id, "viewer-metadata");
        var before = await CountResourcesAsync(Data.TenantId);

        await AssertForbiddenAsync(
            CreateWith(VisibleA.Id, cluster.Name) with { Permission = PostgresPermissions.Write });

        Assert.Equal(before, await CountResourcesAsync(Data.TenantId));
    }

    [Fact]
    public async Task Creating_on_metadata_Postgres_with_write_access_in_both_groups_reaches_the_handler()
    {
        GroupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole>
                { [VisibleA.Id] = TenantRole.Member, [VisibleC.Id] = TenantRole.Member });
        var cluster = await Fixture.DbContext.InsertPostgresClusterAsync(Data.TenantId, VisibleC.Id, "member-metadata");
        var create = CreateWith(VisibleA.Id, cluster.Name);

        using var response = await SendAsync(HttpMethod.Post, create.Route, create.Body);
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode != HttpStatusCode.Forbidden, $"{response.StatusCode} {body}");
        Assert.DoesNotContain("postgres.not-found", body);
        Assert.DoesNotContain(ResourceNotFoundCode, body);
    }

    /// <summary>Whoever may delete the instance learns only how many connections they cannot see.</summary>
    [Fact]
    public async Task Connections_to_a_hidden_group_are_only_counted_before_a_deletion()
    {
        var id = await SeedResourceAsync(Data.TenantId, VisibleA.Id, "connected");
        foreach (var (name, group) in new[] { ("seen-link", VisibleA), ("secret-link", Hidden) })
            await Fixture.Database.InsertResourceConnectionAsync(
                Data.TenantId,
                name,
                ObjectId.GenerateNewId().ToString(),
                group.Id,
                id,
                VisibleA.Id,
                "pole/seaweedfs");
        GroupAccess.Select(Data.TenantId, VisibleA.Id);

        using var response = await Client.GetAsync($"{Route}/connected/deletion");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var deletion = JsonDocument.Parse(body).RootElement;
        Assert.Equal(
            "seen-link",
            Assert.Single(deletion.GetProperty("visible").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(1, deletion.GetProperty("hiddenCount").GetInt32());
        Assert.False(string.IsNullOrEmpty(deletion.GetProperty("confirmation").GetString()));
        Assert.DoesNotContain("secret-link", body);
        Assert.DoesNotContain(Hidden.Id, body);
    }

    private GuardedAction CreateWith(string resourceGroupId, string? metadataPostgres) => new(
        "create",
        "POST",
        Route,
        SeaweedFSPermissions.Write,
        TenantRole.Member,
        new
        {
            name = "scoped-create",
            resourceGroup = new[] { VisibleA, Hidden }.Single(group => group.Id == resourceGroupId).Name,
            mode = metadataPostgres is null ? nameof(SeaweedFSMode.SingleNode) : nameof(SeaweedFSMode.Replicated),
            storage = new { sizeGb = 10, profile = "standard" },
            tags = Array.Empty<string>(),
            metadata = new { postgresCluster = metadataPostgres },
        });
}
