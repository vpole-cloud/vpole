// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Contracts;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceConnections.Application.Endpoints;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Tenants.Domain;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;

namespace Pole.Tests.Integration.ResourceConnections;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class ResourceConnectionEndpointDiscoveryApiTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private static readonly ResourceTypeId SourceType = ResourceTypeId.Create("pole/web-service");
    private static readonly ResourceTypeId DestinationType = RedisConnectionEndpoints.ResourceType;

    [Fact]
    public async Task Viewer_reads_canonical_metadata_without_credentials_or_native_locations_and_GET_does_not_fence()
    {
        var destination = await SeedAsync(DestinationType);
        var source = await SeedAsync(SourceType);
        var sourceWeb = Data.SeedWebService(source.Group.Id, id: source.Id) with
        {
            IsolationScopeId = source.Group.DefaultIsolationScopeId,
        };
        sourceWeb = sourceWeb with
        {
            Spec = sourceWeb.Spec with
            {
                Config = sourceWeb.Spec.Config with
                {
                    EnvironmentVariables = ImmutableDictionary<string, string>.Empty.Add(
                        "PRIVATE_SETTING",
                        "private-environment-canary"),
                },
            },
        };
        await Fixture.Database
            .GetCollection<WebService>("WebServices")
            .ReplaceOneAsync(item => item.Id == sourceWeb.Id, sourceWeb);
        var target = Id();
        await PlaceAsync(destination, DestinationType, target);
        await PlaceAsync(source, SourceType, target);
        var tenant = await Fixture.DbContext.Tenants.Find(x => x.Id == Data.TenantId).SingleAsync();
        await Fixture.DbContext.Tenants.ReplaceOneAsync(
            x => x.Id == tenant.Id,
            tenant with
            {
                Members = ImmutableList.Create(
                    TenantFactory.CreateMember(Data.TenantId, Data.UserId, Data.UserEmail, TenantRole.Viewer)),
            });
        var body = await Client.GetStringAsync(UriFor(destination.Id.ToUpperInvariant(), source.Id.ToUpperInvariant()));
        var discovered = JsonSerializer.Deserialize<ResourceConnectionEndpointsDto>(
            body,
            PoleHttpJson.CreateSerializerOptions())!;
        Assert.Equal(destination.Id, discovered.ResourceId);
        var endpoint = Assert.Single(discovered.Endpoints);
        Assert.Equal("redis", endpoint.Protocol);
        Assert.Equal(6379, endpoint.Port);
        Assert.Equal("Eligible", discovered.Topology.Status);
        Assert.DoesNotContain("private-native-namespace", body);
        Assert.DoesNotContain("private-environment-canary", body);
        Assert.DoesNotContain("svc.cluster.local", body);
        Assert.Equal(
            0,
            (await Fixture.DbContext.ResourceRegistrations.Find(x => x.ResourceId == destination.Id).SingleAsync())
            .ReferenceFence);
        Client.DefaultRequestHeaders.Remove(TenantHeaders.TenantId);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.GetAsync(UriFor(destination.Id))).StatusCode);
    }

    [Fact]
    public async Task Foreign_destination_and_foreign_source_have_the_same_safe_missing_response_as_missing_ones()
    {
        var destination = await SeedAsync(DestinationType);
        var source = await SeedAsync(SourceType);
        var foreignDestination = await SeedAsync(DestinationType, Id());
        var foreignSource = await SeedAsync(SourceType, Id());
        using var destinationResponse = await Client.GetAsync(UriFor(foreignDestination.Id, source.Id));
        using var sourceResponse = await Client.GetAsync(UriFor(destination.Id, foreignSource.Id));
        Assert.Equal(HttpStatusCode.NotFound, destinationResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, sourceResponse.StatusCode);
        var first = await destinationResponse.Content.ReadAsStringAsync();
        var second = await sourceResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain(foreignDestination.Group.Id, first);
        Assert.DoesNotContain(foreignSource.Group.Id, second);
        Assert.DoesNotContain("private", second);
        // Each foreign resource is its owner's 404, exactly like a resource of that type that does not exist.
        using var missingDestination = await Client.GetAsync(UriFor(Id(), source.Id));
        using var missingSource = await Client.GetAsync(UriFor(destination.Id, Id()));
        Assert.Equal("redis-services.not-found", Code(first));
        Assert.Equal("web-services.not-found", Code(second));
        Assert.Equal(Code(await missingDestination.Content.ReadAsStringAsync()), Code(first));
        Assert.Equal(Code(await missingSource.Content.ReadAsStringAsync()), Code(second));
    }

    private static string? Code(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("code").GetString();
    }

    [Fact]
    public async Task Distinguishes_unsupported_resource_empty_endpoint_set_and_missing_provider_resource()
    {
        var unsupported = await SeedAsync(ResourceTypeId.Create("example/unsupported"));
        var empty = await SeedAsync(SourceType);
        var emptyWeb = Data.SeedWebService(empty.Group.Id, id: empty.Id) with
        {
            IsolationScopeId = empty.Group.DefaultIsolationScopeId,
        };
        emptyWeb = emptyWeb with
        {
            Spec = emptyWeb.Spec with { Config = emptyWeb.Spec.Config with { PortMappings = [] } },
        };
        await Fixture.Database
            .GetCollection<WebService>("WebServices")
            .ReplaceOneAsync(item => item.Id == emptyWeb.Id, emptyWeb);
        // Discovery is authorized in the resource's group through its owner's named locator: a type without one,
        // such as a plugin resource, is rejected before any registration lookup.
        using (var unsupportedResult = await Client.GetAsync(
                   $"/api/v1/resource-connections/endpoints?resourceType=example%2Funsupported&resourceId={unsupported.Id}"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, unsupportedResult.StatusCode);
            Assert.Contains("resourceType", await unsupportedResult.Content.ReadAsStringAsync());
        }

        var emptyResult = await Client.GetFromJsonAsync<ResourceConnectionEndpointsDto>(
            $"/api/v1/resource-connections/endpoints?resourceType=pole%2Fweb-service&resourceId={empty.Id}");
        Assert.Equal("Supported", emptyResult!.Availability);
        Assert.Empty(emptyResult.Endpoints);
        Assert.Equal("NotEvaluated", emptyResult.Topology.Status);
        var missing = await SeedAsync(DestinationType);
        await Fixture.Database.GetCollection<Redis>("RedisServices").DeleteOneAsync(x => x.Id == missing.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync(UriFor(missing.Id))).StatusCode);
    }

    [Theory]
    [InlineData(false, true, "SourceHasNoPlacements")]
    [InlineData(false, false, "SourceHasNoPlacements")]
    [InlineData(true, false, "DestinationHasNoPlacement")]
    public async Task Reports_fixed_topology_reasons(
        bool withSource,
        bool withDestination,
        string reason)
    {
        var source = await SeedAsync(SourceType);
        var destination = await SeedAsync(DestinationType);
        if (withSource)
            await PlaceAsync(source, SourceType, Id());
        if (withDestination)
            await PlaceAsync(destination, DestinationType, Id());
        var result = await Client.GetFromJsonAsync<ResourceConnectionEndpointsDto>(UriFor(destination.Id, source.Id));
        Assert.Equal("Ineligible", result!.Topology.Status);
        Assert.Equal(reason, result.Topology.ReasonCode);
    }

    /// <summary>A deleted Redis keeps its placement until its erasure, so the placement does not say it.</summary>
    [Fact]
    public async Task A_deleted_source_is_not_eligible_although_it_still_has_a_placement()
    {
        var source = await SeedAsync(DestinationType);
        var destination = await SeedAsync(DestinationType);
        await PlaceAsync(source, DestinationType, Id());
        await PlaceAsync(destination, DestinationType, Id());
        var uri = $"{UriFor(destination.Id)}&sourceResourceType=pole%2Fredis&sourceResourceId={source.Id}";
        Assert.Equal("Eligible", (await Client.GetFromJsonAsync<ResourceConnectionEndpointsDto>(uri))!.Topology.Status);

        var services = Fixture.Database.GetCollection<Redis>("RedisServices");
        var redis = await services.Find(item => item.Id == source.Id).SingleAsync();
        await services.ReplaceOneAsync(
            item => item.Id == source.Id,
            redis.BeginDeletion(DateTime.UtcNow, TimeSpan.FromDays(7)));

        var topology = (await Client.GetFromJsonAsync<ResourceConnectionEndpointsDto>(uri))!.Topology;
        Assert.Equal(("Ineligible", "SourceDeleted"), (topology.Status, topology.ReasonCode));
    }

    [Fact]
    public async Task Stale_cross_group_and_scope_discovery_cannot_admit_a_source_that_lost_its_placement()
    {
        var source = await SeedAsync(SourceType);
        var destination = await SeedAsync(DestinationType);
        var target = Id();
        await PlaceAsync(source, SourceType, target);
        await PlaceAsync(destination, DestinationType, target);
        var discovered
            = await Client.GetFromJsonAsync<ResourceConnectionEndpointsDto>(UriFor(destination.Id, source.Id));
        Assert.Equal("Eligible", discovered!.Topology.Status);
        Assert.NotEqual(source.Group.DefaultIsolationScopeId, destination.Group.DefaultIsolationScopeId);
        await Fixture.DbContext.ResourceDeployments.DeleteOneAsync(item => item.ResourceId == source.Id);
        var sourceName = (await Fixture.Database
            .GetCollection<WebService>("WebServices")
            .Find(item => item.Id == source.Id)
            .SingleAsync()).Name;
        var destinationName = (await Fixture.Database
            .GetCollection<Redis>("RedisServices")
            .Find(item => item.Id == destination.Id)
            .SingleAsync()).Name;
        var response = await Client.PostAsJsonAsync(
            "/api/v1/resource-connections",
            new CreateResourceConnectionBody(
                "stale",
                new ResourceReference("WebService", sourceName),
                new ResourceReference("RedisService", destinationName),
                "redis"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<ResourceConnection>("ResourceConnections")
                .CountDocumentsAsync(x => x.TenantId == Data.TenantId));
        Assert.Equal(
            0,
            await Fixture.DbContext.CountOutboxMessagesAsync(
                Data.TenantId,
                "pole.resource-connections/v1/resource-connection-created"));
        var latest = await Client.GetFromJsonAsync<ResourceConnectionEndpointsDto>(UriFor(destination.Id, source.Id));
        Assert.Equal("SourceHasNoPlacements", latest!.Topology.ReasonCode);
    }

    [Theory]
    [InlineData("resourceType=invalid&resourceId=507f1f77bcf86cd799439011")]
    [InlineData("resourceType=pole%2Fredis&resourceId=invalid")]
    [InlineData("resourceType=pole%2Fredis&resourceId=507f1f77bcf86cd799439011&sourceResourceType=pole%2Fweb-service")]
    [InlineData(
        "resourceType=pole%2Fredis&resourceId=507f1f77bcf86cd799439011&sourceResourceId=507f1f77bcf86cd799439011")]
    public async Task Rejects_invalid_identity_or_partial_source_pair(string query) => Assert.Equal(
        HttpStatusCode.BadRequest,
        (await Client.GetAsync($"/api/v1/resource-connections/endpoints?{query}")).StatusCode);

    private async Task<Reference> SeedAsync(ResourceTypeId type, string? tenant = null)
    {
        tenant ??= Data.TenantId;
        var group = await Fixture.DbContext.InsertResourceGroupAsync(
            Data.SeedResourceGroup($"group-{Id()[^12..]}", tenant));
        var id = Id();
        await Fixture.DbContext.ResourceRegistrations.InsertOneAsync(
            ResourceRegistrationFactory.Create(
                tenant,
                group.Id,
                type,
                id,
                "Example resource",
                type.Value.StartsWith("pole/", StringComparison.Ordinal) ? null : type.Value.Split('/')[0],
                new ResourceRegistrationFactory.CreateOptions(Id(), DateTime.UtcNow)));
        if (type == DestinationType)
            await Fixture.Database
                .GetCollection<Redis>("RedisServices")
                .InsertOneAsync(
                    RedisFactory.Create(
                        tenant,
                        $"cache-{Id()}",
                        group.Id,
                        new RedisSpec(new Storage(1, Id())),
                        RedisFactory.DefaultCreateOptions with { Id = id }));
        // Discovery is authorized in each resource's group through its owner's locator.
        if (type == SourceType)
            await Fixture.DbContext.InsertWebServiceAsync(
                Data.SeedWebService(group.Id, tenant, id: id) with
                {
                    IsolationScopeId = group.DefaultIsolationScopeId
                });
        return new Reference(id, group);
    }

    private async Task PlaceAsync(
        Reference reference,
        ResourceTypeId type,
        string target)
    {
        var placement = ResolvedResourcePlacement.Create(
            Id(),
            target,
            "private-native-namespace",
            1,
            1,
            null,
            null,
            ResourceDeploymentTestData.Compute(),
            DateTime.UtcNow);
        await Fixture.DbContext.ResourceDeployments.InsertOneAsync(
            ResourceDeploymentFactory.Create(
                reference.Group.TenantId,
                type,
                reference.Id,
                reference.Group.Id,
                reference.Group.DefaultIsolationScopeId,
                placement,
                ResourcePlacementCapability.SingleTarget,
                true,
                ResourceDeploymentFactory.DefaultOptions with
                {
                    Id = Id(),
                    CreatedAtUtc = DateTime.UtcNow,
                }));
    }

    private static string UriFor(string id, string? source = null) =>
        $"/api/v1/resource-connections/endpoints?resourceType=pole%2Fredis&resourceId={id}" + (source is null
            ? ""
            : $"&sourceResourceType=pole%2Fweb-service&sourceResourceId={source}");

    private static string Id() => ObjectId.GenerateNewId().ToString();

    private sealed record Reference(
        string Id,
        ResourceGroup Group
    );
}
