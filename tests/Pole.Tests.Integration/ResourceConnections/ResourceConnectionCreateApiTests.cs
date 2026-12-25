// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Contracts;
using Pole.Features.RedisServices.Domain;
using Pole.Features.Request;
using Pole.Features.ResourceConnections.Application.Endpoints;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Tenants.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;

namespace Pole.Tests.Integration.ResourceConnections;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class ResourceConnectionCreateApiTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string CreatedEventType = "pole.resource-connections/v1/resource-connection-created";

    private const string DeletionEventType = "pole.resource-connections/v1/resource-connection-deletion-requested";

    private static readonly ResourceTypeId SourceType = ResourceTypeId.Create("pole/web-service");

    private IMongoCollection<ResourceConnection> Connections =>
        Fixture.Database.GetCollection<ResourceConnection>("ResourceConnections");

    [Fact]
    public async Task Create_AcceptsCrossGroupPlacementsWithSnapshotsAndAtomicOutbox()
    {
        var sourceId = Id();
        var destinationId = Id();
        var targetId = Id();
        var sourceGroup = await SeedReferenceAsync(SourceType, sourceId, "source-group");
        var destinationGroup = await SeedReferenceAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            "destination-group");
        var sourceDeployment = await SeedDeploymentAsync(
            SourceType,
            sourceId,
            sourceGroup,
            targetId,
            "source-namespace");
        var destinationDeployment = await SeedDeploymentAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            destinationGroup,
            targetId,
            "destination-namespace");

        using var response = await Client.PostAsJsonAsync(
            "/api/v1/resource-connections",
            Body());

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var accepted = await response.Content.ReadFromJsonAsync<CreateResourceConnectionResponse>();
        Assert.NotNull(accepted);
        Assert.Equal("Pending", accepted.Status);
        var connection = await Connections.Find(item => item.Id == accepted.Id).SingleAsync();
        var active = Assert.IsType<ActiveResourceConnection>(connection.Lifecycle);
        var snapshot = Assert.Single(active.Targets).Snapshot;
        Assert.Equal(sourceDeployment.Id, Assert.Single(snapshot.Sources).ResourceDeploymentId);
        Assert.Equal("source-namespace", snapshot.Sources[0].Namespace);
        Assert.Equal(destinationDeployment.Id, snapshot.DestinationResourceDeploymentId);
        Assert.Equal("destination-namespace", snapshot.DestinationNamespace);
        Assert.Equal(6379, snapshot.DestinationPort);
        Assert.Equal(1, await Fixture.DbContext.CountOutboxMessagesAsync(Data.TenantId, CreatedEventType));
        Assert.Equal(
            1,
            (await Fixture.DbContext.ResourceRegistrations.Find(item => item.ResourceId == sourceId).SingleAsync())
            .ReferenceFence);
        Assert.Equal(
            1,
            (await Fixture.DbContext.ResourceRegistrations.Find(item => item.ResourceId == destinationId).SingleAsync())
            .ReferenceFence);

        using var duplicate = await Client.PostAsJsonAsync(
            "/api/v1/resource-connections",
            Body());
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(1, await Connections.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        Assert.Equal(1, await Fixture.DbContext.CountOutboxMessagesAsync(Data.TenantId, CreatedEventType));
    }

    [Fact]
    public async Task Create_RejectsMissingMatchingDestinationWithoutWrites()
    {
        var sourceId = Id();
        var destinationId = Id();
        var sourceGroup = await SeedReferenceAsync(SourceType, sourceId, "source-group");
        var destinationGroup = await SeedReferenceAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            "destination-group");
        await SeedDeploymentAsync(SourceType, sourceId, sourceGroup, Id(), "source-namespace");
        await SeedDeploymentAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            destinationGroup,
            Id(),
            "destination-namespace");

        using var response = await Client.PostAsJsonAsync(
            "/api/v1/resource-connections",
            Body());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(0, await Connections.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        Assert.Equal(0, await Fixture.DbContext.CountOutboxMessagesAsync(Data.TenantId, CreatedEventType));
        Assert.Equal(
            0,
            (await Fixture.DbContext.ResourceRegistrations.Find(item => item.ResourceId == sourceId).SingleAsync())
            .ReferenceFence);
        Assert.Equal(
            0,
            (await Fixture.DbContext.ResourceRegistrations.Find(item => item.ResourceId == destinationId).SingleAsync())
            .ReferenceFence);
    }

    [Fact]
    public async Task Create_ResolvesEverySourceTargetIntoOnePendingPolicyTarget()
    {
        var sourceId = Id();
        var destinationId = Id();
        var firstTarget = Id();
        var secondTarget = Id();
        var sourceGroup = await SeedReferenceAsync(SourceType, sourceId, "source-group");
        var destinationGroup = await SeedReferenceAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            "destination-group");
        await SeedDeploymentAsync(SourceType, sourceId, sourceGroup, firstTarget, "source-first");
        await SeedDeploymentAsync(SourceType, sourceId, sourceGroup, secondTarget, "source-second");
        await SeedDeploymentAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            destinationGroup,
            firstTarget,
            "destination-first");
        await SeedDeploymentAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            destinationGroup,
            secondTarget,
            "destination-second");

        using var response = await Client.PostAsJsonAsync(
            "/api/v1/resource-connections",
            Body());

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var connection = await Connections.Find(item => item.Name == "orders-cache").SingleAsync();
        var active = Assert.IsType<ActiveResourceConnection>(connection.Lifecycle);
        Assert.Equal(2, active.Targets.Count);
        Assert.Equal(
            new[] { firstTarget, secondTarget }.OrderBy(id => id),
            active.Targets.Select(target => target.Snapshot.TargetId).OrderBy(id => id));
        Assert.All(active.Targets, target => Assert.IsType<PendingConnectionApply>(target.Status));
        Assert.Equal(1, await Fixture.DbContext.CountOutboxMessagesAsync(Data.TenantId, CreatedEventType));
    }

    [Fact]
    public async Task Create_RejectsCrossTenantDestinationAsMissing()
    {
        var sourceId = Id();
        var destinationId = Id();
        var sourceGroup = await SeedReferenceAsync(SourceType, sourceId, "source-group");
        var foreignTenant = Id();
        await SeedReferenceAsync(RedisConnectionEndpoints.ResourceType, destinationId, "foreign-group", foreignTenant);
        await SeedDeploymentAsync(SourceType, sourceId, sourceGroup, Id(), "source-namespace");

        using var response = await Client.PostAsJsonAsync(
            "/api/v1/resource-connections",
            Body() with
            {
                Destination = new ResourceReference("RedisService", "foreign-group"),
            });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, await Connections.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        Assert.Equal(0, await Fixture.DbContext.CountOutboxMessagesAsync(Data.TenantId, CreatedEventType));
    }

    [Fact]
    public async Task Create_RejectsEmptySourcePlacementWithoutWrites()
    {
        var sourceId = Id();
        var destinationId = Id();
        await SeedReferenceAsync(SourceType, sourceId, "source-group");
        await SeedReferenceAsync(RedisConnectionEndpoints.ResourceType, destinationId, "destination-group");

        using var response = await Client.PostAsJsonAsync(
            "/api/v1/resource-connections",
            Body());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(0, await Connections.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        Assert.Equal(0, await Fixture.DbContext.CountOutboxMessagesAsync(Data.TenantId, CreatedEventType));
    }

    [Fact]
    public async Task Create_RejectsAmbiguousDestinationOnOneSourceTargetWithoutWrites()
    {
        var sourceId = Id();
        var destinationId = Id();
        var targetId = Id();
        var sourceGroup = await SeedReferenceAsync(SourceType, sourceId, "source-group");
        var destinationGroup = await SeedReferenceAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            "destination-group");
        await SeedDeploymentAsync(SourceType, sourceId, sourceGroup, targetId, "source-namespace");
        await SeedDeploymentAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            destinationGroup,
            targetId,
            "destination-namespace-one");
        await SeedDeploymentAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            destinationGroup,
            targetId,
            "destination-namespace-two");

        using var response = await Client.PostAsJsonAsync(
            "/api/v1/resource-connections",
            Body());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(0, await Connections.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        Assert.Equal(0, await Fixture.DbContext.CountOutboxMessagesAsync(Data.TenantId, CreatedEventType));
    }

    [Fact]
    public async Task Create_RequiresMemberOrHigherTenantRole()
    {
        var sourceId = Id();
        var destinationId = Id();
        var targetId = Id();
        var sourceGroup = await SeedReferenceAsync(SourceType, sourceId, "source-group");
        var destinationGroup = await SeedReferenceAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            "destination-group");
        await SeedDeploymentAsync(SourceType, sourceId, sourceGroup, targetId, "source-namespace");
        await SeedDeploymentAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            destinationGroup,
            targetId,
            "destination-namespace");

        await SetTenantRoleAsync(TenantRole.Viewer);
        using var rejected = await Client.PostAsJsonAsync(
            "/api/v1/resource-connections",
            Body("viewer-link"));
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        foreach (var role in new[] { TenantRole.Member, TenantRole.Admin, TenantRole.Owner })
        {
            await SetTenantRoleAsync(role);
            using var accepted = await Client.PostAsJsonAsync(
                "/api/v1/resource-connections",
                Body($"{role.ToString().ToLowerInvariant()}-link"));
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        }
    }

    [Fact]
    public async Task Create_RejectsUnpublishedSourceAndEndpointWithoutWrites()
    {
        var sourceId = Id();
        var destinationId = Id();
        await SeedReferenceAsync(SourceType, sourceId, "source-group");
        await SeedReferenceAsync(RedisConnectionEndpoints.ResourceType, destinationId, "destination-group");
        using var unsupportedSource = await Client.PostAsJsonAsync(
            "/api/v1/resource-connections",
            Body() with
            {
                Source = new ResourceReference("Widget", "source-group"),
            });
        // Creation is authorized in the source's group, so a kind that is not registered is rejected first.
        Assert.Equal(HttpStatusCode.BadRequest, unsupportedSource.StatusCode);
        Assert.Contains("source.kind", await unsupportedSource.Content.ReadAsStringAsync());
        using var unsupportedEndpoint = await Client.PostAsJsonAsync(
            "/api/v1/resource-connections",
            Body() with
            {
                Endpoint = "arbitrary-port",
            });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupportedEndpoint.StatusCode);
        Assert.Equal(0, await Connections.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        Assert.Equal(0, await Fixture.DbContext.CountOutboxMessagesAsync(Data.TenantId, CreatedEventType));
        Assert.Equal(
            0,
            (await Fixture.DbContext.ResourceRegistrations.Find(item => item.ResourceId == sourceId).SingleAsync())
            .ReferenceFence);
        Assert.Equal(
            0,
            (await Fixture.DbContext.ResourceRegistrations.Find(item => item.ResourceId == destinationId).SingleAsync())
            .ReferenceFence);
    }

    [Fact]
    public async Task GetListAndDelete_ExposePendingThenDeletingAndKeepCleanupSnapshot()
    {
        var sourceId = Id();
        var destinationId = Id();
        var targetId = Id();
        var sourceGroup = await SeedReferenceAsync(SourceType, sourceId, "source-group");
        var destinationGroup = await SeedReferenceAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            "destination-group");
        await SeedDeploymentAsync(SourceType, sourceId, sourceGroup, targetId, "source-namespace");
        await SeedDeploymentAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            destinationGroup,
            targetId,
            "destination-namespace");
        using var created = await Client.PostAsJsonAsync("/api/v1/resource-connections", Body());
        var accepted = await created.Content.ReadFromJsonAsync<CreateResourceConnectionResponse>();
        Assert.NotNull(accepted);

        await SetTenantRoleAsync(TenantRole.Viewer);
        using var read = await Client.GetAsync($"/api/v1/resource-connections/{accepted.Id}");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var detail = await read.Content.ReadFromJsonAsync<ResourceConnectionDto>();
        Assert.NotNull(detail);
        Assert.Equal("Pending", detail.Status);
        var target = Assert.Single(detail.Targets);
        Assert.Equal(targetId, target.TargetId);
        Assert.Equal("destination-group-svc.destination-namespace.svc.cluster.local", target.Host);
        Assert.Equal(6379, target.Port);

        using var listed = await Client.GetAsync("/api/v1/resource-connections?pageNumber=1&pageSize=10");
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var page = await listed.Content.ReadFromJsonAsync<PaginatedResponse<ResourceConnectionDto>>();
        Assert.NotNull(page);
        Assert.Equal(1, page.TotalCount);
        Assert.Single(page.Items);

        using var sourceFiltered = await Client.GetAsync(
            $"/api/v1/resource-connections?pageNumber=1&pageSize=10&sourceResourceType=pole/web-service&sourceResourceId={sourceId}");
        Assert.Equal(HttpStatusCode.OK, sourceFiltered.StatusCode);
        Assert.Equal(
            accepted.Id,
            Assert.Single(
                    (await sourceFiltered.Content.ReadFromJsonAsync<PaginatedResponse<ResourceConnectionDto>>())!.Items)
                .Id);
        using var unrelatedSource = await Client.GetAsync(
            $"/api/v1/resource-connections?pageNumber=1&pageSize=10&sourceResourceType=pole/web-service&sourceResourceId={Id()}");
        Assert.Equal(
            0,
            (await unrelatedSource.Content.ReadFromJsonAsync<PaginatedResponse<ResourceConnectionDto>>())!.TotalCount);
        using var incompleteFilter = await Client.GetAsync(
            $"/api/v1/resource-connections?pageNumber=1&pageSize=10&sourceResourceId={sourceId}");
        Assert.Equal(HttpStatusCode.BadRequest, incompleteFilter.StatusCode);

        using var deniedDelete = await Client.DeleteAsync($"/api/v1/resource-connections/{accepted.Name}");
        Assert.Equal(HttpStatusCode.Forbidden, deniedDelete.StatusCode);
        await SetTenantRoleAsync(TenantRole.Member);
        using var deletion = await Client.DeleteAsync($"/api/v1/resource-connections/{accepted.Name}");
        Assert.Equal(HttpStatusCode.Accepted, deletion.StatusCode);
        var persisted = await Connections.Find(item => item.Id == accepted.Id).SingleAsync();
        var cleanup = Assert.IsType<DeletingResourceConnection>(persisted.Lifecycle);
        Assert.Equal("source-namespace", Assert.Single(cleanup.Targets).Snapshot.Sources[0].Namespace);
        Assert.Equal(1, await Fixture.DbContext.CountOutboxMessagesAsync(Data.TenantId, DeletionEventType));

        using var repeated = await Client.DeleteAsync($"/api/v1/resource-connections/{accepted.Name}");
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
        Assert.Equal(1, await Fixture.DbContext.CountOutboxMessagesAsync(Data.TenantId, DeletionEventType));
        using var deletingRead = await Client.GetAsync($"/api/v1/resource-connections/{accepted.Id}");
        Assert.Equal("Deleting", (await deletingRead.Content.ReadFromJsonAsync<ResourceConnectionDto>())!.Status);
    }

    [Fact]
    public async Task Delete_with_the_read_ETag_removes_that_version_and_refuses_another()
    {
        await SeedConnectableAsync();
        using var created = await Client.PostAsJsonAsync("/api/v1/resource-connections", Body());
        var accepted = (await created.Content.ReadFromJsonAsync<CreateResourceConnectionResponse>())!;
        Assert.Equal($"/api/v1/resource-connections/{accepted.Id}", created.Headers.Location?.OriginalString);
        using var read = await Client.GetAsync($"/api/v1/resource-connections/{accepted.Id}");
        var tag = read.Headers.ETag!.Tag;
        Assert.Equal($"\"{accepted.Id}.{accepted.Generation}\"", tag);

        foreach (var outdated in new[] { $"\"{accepted.Id}.{accepted.Generation + 1}\"", $"\"{Id()}.1\"", "unreadable" })
        {
            using var refused = await DeleteAsync(accepted.Name, outdated);
            Assert.Equal(HttpStatusCode.PreconditionFailed, refused.StatusCode);
            Assert.Contains("resource-connections.version-changed", await refused.Content.ReadAsStringAsync());
        }

        Assert.IsType<ActiveResourceConnection>(
            (await Connections.Find(item => item.Id == accepted.Id).SingleAsync()).Lifecycle);
        Assert.Equal(0, await Fixture.DbContext.CountOutboxMessagesAsync(Data.TenantId, DeletionEventType));

        using var deleted = await DeleteAsync(accepted.Name, tag);
        Assert.Equal(HttpStatusCode.Accepted, deleted.StatusCode);
        Assert.Equal(1, await Fixture.DbContext.CountOutboxMessagesAsync(Data.TenantId, DeletionEventType));
    }

    [Fact]
    public async Task Delete_answers_a_missing_name_and_an_ID_like_a_hidden_connection()
    {
        await SeedConnectableAsync();
        using var created = await Client.PostAsJsonAsync("/api/v1/resource-connections", Body());
        var accepted = (await created.Content.ReadFromJsonAsync<CreateResourceConnectionResponse>())!;

        foreach (var name in new[] { "missing", accepted.Id })
        {
            using var response = await DeleteAsync(name);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Contains("resource-connections.not-found", body);
            Assert.Contains("resourceName", body);
        }
    }

    [Theory]
    [InlineData("""{ "name": "orders-cache", "destination": { "kind": "RedisService", "name": "destination-group" }, "endpoint": "redis" }""")]
    [InlineData("""{ "name": "orders-cache", "source": null, "destination": { "kind": "RedisService", "name": "destination-group" }, "endpoint": "redis" }""")]
    [InlineData("""{ "name": "orders-cache", "source": { "kind": "WebService", "name": "source\u0000group" }, "destination": { "kind": "RedisService", "name": "destination-group" }, "endpoint": "redis" }""")]
    [InlineData("""{ "name": "orders-cache", "source": { "kind": "WebService" }, "destination": { "kind": "RedisService", "name": "destination-group" }, "endpoint": "redis" }""")]
    [InlineData("""{ "name": "orders-cache", "source": { "name": "source-group" }, "destination": { "kind": "RedisService", "name": "destination-group" }, "endpoint": "redis" }""")]
    [InlineData("""{ "name": "Orders", "source": { "kind": "WebService", "name": "source-group" }, "destination": { "kind": "RedisService", "name": "destination-group" }, "endpoint": "redis" }""")]
    [InlineData("""{ "name": "orders-cache", "source": { "kind": "WebService", "name": "source-group" }, "destination": { "kind": "RedisService", "name": "destination-group" } }""")]
    [InlineData("null")]
    public async Task Create_refuses_an_incomplete_body(string json)
    {
        await SeedConnectableAsync();

        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await Client.PostAsync("/api/v1/resource-connections", content);

        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await Connections.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
    }

    [Fact]
    public async Task List_RejectsAnOffsetBeyondMongoSkipRange()
    {
        using var response = await Client.GetAsync("/api/v1/resource-connections?pageNumber=2147483647&pageSize=100");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Get_ShowsRetiringCleanupFailureAlongsideCurrentTarget()
    {
        var original = ConnectionTargetSnapshot.Create(
            Id(),
            Id(),
            Id(),
            "old-namespace",
            "cache-svc",
            6379,
            6379,
            [new ConnectionSourcePlacement(Id(), Id(), "source-namespace")]);
        var connection = ResourceConnectionFactory.Create(
                Id(),
                Data.TenantId,
                "moved-cache",
                SourceType,
                Id(),
                "source-group",
                RedisConnectionEndpoints.ResourceType,
                Id(),
                "destination-group",
                "redis",
                [original])
            .RefreshResolvedTargets(
            [
                original with
                {
                    DestinationRuntimeCellId = Id(),
                    DestinationNamespace = "new-namespace",
                },
            ]);
        var failed = Assert.IsType<ConnectionCleanupRecorded>(
                connection.RecordCleanupFailure(
                        original.PolicyLocation,
                        connection.Generation,
                        "TargetUnavailable",
                        DateTime.UtcNow)
                    .Value)
            .Connection;
        await Connections.InsertOneAsync(failed);

        using var response = await Client.GetAsync($"/api/v1/resource-connections/{failed.Id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var read = await response.Content.ReadFromJsonAsync<ResourceConnectionDto>();
        Assert.NotNull(read);
        Assert.Equal("Failed", read.Status);
        Assert.Equal(2, read.Targets.Count);
        Assert.Contains(
            read.Targets,
            target => target.Phase == "Cleanup" && target.Status == "Failed" &&
                target.FailureCode == "TargetUnavailable" &&
                target.Host == "cache-svc.old-namespace.svc.cluster.local");
        Assert.Contains(
            read.Targets,
            target => target.Phase == "Apply" && target.Status == "Pending" &&
                target.Host == "cache-svc.new-namespace.svc.cluster.local");
    }

    private async Task SeedConnectableAsync()
    {
        var (sourceId, destinationId, targetId) = (Id(), Id(), Id());
        var source = await SeedReferenceAsync(SourceType, sourceId, "source-group");
        var destination = await SeedReferenceAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            "destination-group");
        await SeedDeploymentAsync(SourceType, sourceId, source, targetId, "source-namespace");
        await SeedDeploymentAsync(
            RedisConnectionEndpoints.ResourceType,
            destinationId,
            destination,
            targetId,
            "destination-namespace");
    }

    private async Task<HttpResponseMessage> DeleteAsync(string name, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/resource-connections/{name}");
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await Client.SendAsync(request);
    }

    private async Task SetTenantRoleAsync(TenantRole role)
    {
        var tenant = await Fixture.DbContext.Tenants.Find(item => item.Id == Data.TenantId).SingleAsync();
        await Fixture.DbContext.Tenants.ReplaceOneAsync(
            item => item.Id == tenant.Id,
            tenant with
            {
                Members = ImmutableList.Create(
                    TenantFactory.CreateMember(Data.TenantId, Data.UserId, Data.UserEmail, role)),
            });
    }

    private async Task<ResourceGroup> SeedReferenceAsync(
        ResourceTypeId resourceType,
        string resourceId,
        string groupName,
        string? tenantId = null)
    {
        tenantId ??= Data.TenantId;
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup(groupName, tenantId));
        await Fixture.DbContext.ResourceRegistrations.InsertOneAsync(
            ResourceRegistrationFactory.Create(
                tenantId,
                group.Id,
                resourceType,
                resourceId,
                groupName,
                owningPluginId: null,
                new ResourceRegistrationFactory.CreateOptions(Id(), DateTime.UtcNow)));
        if (resourceType == RedisConnectionEndpoints.ResourceType)
            await Fixture.Database
                .GetCollection<Redis>("RedisServices")
                .InsertOneAsync(
                    RedisFactory.Create(
                        tenantId,
                        groupName,
                        group.Id,
                        new RedisSpec(new Storage(1, Id())),
                        RedisFactory.DefaultCreateOptions with { Id = resourceId }));
        // Creation is authorized in the source's group through the WebService's own locator.
        if (resourceType == SourceType)
            await Fixture.DbContext.InsertWebServiceAsync(
                Data.SeedWebService(group.Id, tenantId, groupName, resourceId) with
                {
                    IsolationScopeId = group.DefaultIsolationScopeId,
                });
        return group;
    }

    private async Task<ResourceDeployment> SeedDeploymentAsync(
        ResourceTypeId resourceType,
        string resourceId,
        ResourceGroup group,
        string targetId,
        string kubernetesNamespace)
    {
        var now = DateTime.UtcNow;
        var placement = ResolvedResourcePlacement.Create(
            Id(),
            targetId,
            kubernetesNamespace,
            runtimeCellGeneration: 1,
            targetWorkloadConfigurationRevision: 1,
            ingress: null,
            storage: null,
            ResourceDeploymentTestData.Compute(),
            now);
        var deployment = ResourceDeploymentFactory.Create(
            group.TenantId,
            resourceType,
            resourceId,
            group.Id,
            group.DefaultIsolationScopeId,
            placement,
            ResourcePlacementCapability.MultiTarget,
            runtimeCellReady: true,
            ResourceDeploymentFactory.DefaultOptions with
            {
                Id = Id(),
                CreatedAtUtc = now,
            });
        await Fixture.DbContext.ResourceDeployments.InsertOneAsync(deployment);
        return deployment;
    }

    /// <summary>The seeded resources have the names of their groups.</summary>
    private static CreateResourceConnectionBody Body(string name = "orders-cache") => new(
        name,
        new ResourceReference("WebService", "source-group"),
        new ResourceReference("RedisService", "destination-group"),
        RedisConnectionEndpoints.Redis.Id);

    private static string Id() => ObjectId.GenerateNewId().ToString();
}
