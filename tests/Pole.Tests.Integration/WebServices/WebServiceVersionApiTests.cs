// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Pole.Features.Domains.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

[Collection(IntegrationTestCollection.Global4)]
public sealed class WebServiceVersionApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string Name = "versioned";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The active revision moves with every release, the version only with the configuration.</summary>
    [Fact]
    public async Task The_version_moves_with_the_configuration_and_not_with_every_release()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var body = Data.CreateWebServiceRequest(group.Id, Name).Body;
        using var createdResponse = await Client.PostAsJsonAsync("/api/v1/web-services", body);
        var created = await ReadAsync<CreateWebServiceResponse>(createdResponse);
        var service = $"/api/v1/web-services/{created.WebServiceId}";
        await AssertVersionAsync(version: 1, activeRevision: 1);

        using (var redeployed = await Client.PostAsync(
                   $"/api/v1/web-services/{Name}/redeploy?expectedRevision=1",
                   null))
            Assert.Equal(HttpStatusCode.Accepted, redeployed.StatusCode);
        await AssertVersionAsync(version: 1, activeRevision: 2);

        using var zoneResponse = await Client.PostAsJsonAsync(
            "/api/v1/domain-zones/",
            new
            {
                technicalName = "company-zone",
                deploymentTargetId = created.Placement.DeploymentTargetId,
                label = "company",
            });
        var zone = await ReadAsync<TenantDomainZoneSnapshot>(zoneResponse);
        using (var hostname = await Client.PostAsJsonAsync(
                   $"/api/v1/web-services/{Name}/hostnames",
                   new { technicalName = "api-hostname", tenantDomainZoneId = zone.Id, relativeName = "api" }))
            Assert.Equal(HttpStatusCode.Accepted, hostname.StatusCode);
        await AssertVersionAsync(version: 1, activeRevision: 3);

        await SaveAsync(replicas: body.Replicas + 1);
        await AssertVersionAsync(version: 2, activeRevision: 4);

        // Equal values change nothing at all.
        await SaveAsync(replicas: body.Replicas + 1);
        await AssertVersionAsync(version: 2, activeRevision: 4);

        using (var tag = await Client.PatchAsJsonAsync($"{service}/image-tag", new { tag = "2", source = "manual" }))
            Assert.Equal(HttpStatusCode.Accepted, tag.StatusCode);
        await AssertVersionAsync(version: 3, activeRevision: 5);

        async Task SaveAsync(int replicas)
        {
            using var response = await Client.PutAsJsonAsync(
                $"/api/v1/web-services/{Name}",
                new UpdateWebServiceRequestBody(body.Spec!.ToCommand(), body.Tags, body.Exposure, replicas));
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        }

        async Task AssertVersionAsync(long version, long activeRevision)
        {
            using var response = await Client.GetAsync(service);
            var read = await ReadAsync<WebServiceDto>(response);
            Assert.Equal((version, activeRevision), (read.ConfigurationRevision, read.ActiveRevision));
            Assert.Equal($"\"{created.WebServiceId}.{version}\"", response.Headers.ETag!.ToString());
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, content);
        return JsonSerializer.Deserialize<T>(content, JsonOptions)!;
    }
}
