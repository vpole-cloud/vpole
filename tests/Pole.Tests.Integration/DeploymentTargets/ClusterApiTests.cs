// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.DeploymentTargets;

[Collection(IntegrationTestCollection.Global3)]
public sealed class ClusterApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture, IntegrationSchemaProfile.DeploymentTargets)
{
    private const string Route = "/api/v1/cluster";

    [Fact]
    public async Task A_member_sees_what_a_new_application_needs_and_nothing_that_identifies_the_cluster()
    {
        var target = PublicTarget();
        await SaveAsync(target);

        var json = await GetAsync();

        using var body = JsonDocument.Parse(json);
        Assert.Equal(
            ["acceptsWorkloads", "networkPolicy", "publicAccess", "publicBaseDomain"],
            body.RootElement.EnumerateObject().Select(property => property.Name).Order());
        Assert.True(body.RootElement.GetProperty("acceptsWorkloads").GetBoolean());
        Assert.True(body.RootElement.GetProperty("publicAccess").GetBoolean());
        Assert.Equal("apps.example.test", body.RootElement.GetProperty("publicBaseDomain").GetString());
        Assert.Equal("EnforcementAttested", body.RootElement.GetProperty("networkPolicy").GetString());
        foreach (var hidden in new[]
                     { target.Id, target.DisplayName, target.TechnicalName, target.ClusterIdentity, "traefik" })
            Assert.DoesNotContain(hidden, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Every_cause_of_a_pause_gives_the_same_answer()
    {
        var target = PublicTarget();
        var paused = new Dictionary<string, DeploymentTarget>
        {
            ["turned off"] = target with { AcceptsWorkloads = false },
            ["evidence missing"] = target with { Capabilities = DeploymentTargetCapabilities.Unknown(1) },
            ["disabled"] = target with { Enabled = false },
            ["marked for deletion"]
                = target with { DeletionRequestedAtUtc = DateTime.UtcNow, AcceptsWorkloads = false },
        };
        foreach (var (cause, value) in paused)
        {
            await SaveAsync(value);
            var json = await GetAsync();
            Assert.True(
                json ==
                """{"acceptsWorkloads":false,"publicAccess":true,"publicBaseDomain":"apps.example.test","networkPolicy":null}""",
                $"{cause}: {json}");
        }
    }

    [Fact]
    public async Task Without_a_cluster_nothing_can_be_created()
    {
        await Fixture.DbContext.DeploymentTargets.DeleteManyAsync(_ => true);

        Assert.Equal(
            """{"acceptsWorkloads":false,"publicAccess":false,"publicBaseDomain":null,"networkPolicy":null}""",
            await GetAsync());
    }

    [Fact]
    public async Task Only_a_member_of_the_active_tenant_may_read_it()
    {
        await SaveAsync(PublicTarget());
        Client.DefaultRequestHeaders.Remove("X-Pole-Tenant-ID");
        using var withoutTenant = await Client.GetAsync(Route);
        Assert.False(withoutTenant.IsSuccessStatusCode);

        Client.DefaultRequestHeaders.Add("X-Pole-Tenant-ID", ObjectId.GenerateNewId().ToString());
        using var foreignTenant = await Client.GetAsync(Route);
        Assert.False(foreignTenant.IsSuccessStatusCode);
        Assert.DoesNotContain("apps.example.test", await foreignTenant.Content.ReadAsStringAsync());
    }

    private async Task<string> GetAsync()
    {
        using var response = await Client.GetAsync(Route);
        var json = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, json);
        return json;
    }

    private async Task SaveAsync(DeploymentTarget target)
    {
        await Fixture.DbContext.DeploymentTargets.DeleteManyAsync(_ => true);
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
    }

    private static DeploymentTarget PublicTarget() => (TestData.SeedDeploymentTarget() with
    {
        WorkloadConfiguration = DeploymentTargetWorkloadConfiguration.Create(
            DeploymentTargetIngressConfiguration.Create("traefik", "issuer", "apps.example.test"),
            new DeploymentTargetNetworkSources(
                ImmutableDictionary<string, DeploymentTargetNetworkSource>.Empty.Add(
                    "public-ingress",
                    DeploymentTargetCidrNetworkSource.Create("192.0.2.0/24")))),
    }).AttestForTests();
}
