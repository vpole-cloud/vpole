// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Tests.Integration.Infrastructure;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.ResourceGroups;

/// <summary>The state of the deployment that a group's list of resources gives with each resource.</summary>
[Collection(IntegrationTestCollection.Tenant3)]
public sealed class ResourceRegistrationDeploymentTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private bool mayReadDeployments = true;

    protected override void ConfigureTestServices(IServiceCollection services) => services.Replace(
        ServiceDescriptor.Scoped<ITenantPermissionEvaluator>(provider => new Evaluator(
            ActivatorUtilities.CreateInstance<TenantPermissionEvaluator>(provider),
            () => mayReadDeployments)));

    [Fact]
    public async Task Each_resource_has_the_state_of_its_own_deployment_without_a_target()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var retryAt = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var failed = await RegisterAsync(group, "pole/web-service", "failed");
        var deployment = await DeployAsync(
            group,
            "pole/web-service",
            failed,
            new FailedResourceDeploymentState(
                1,
                ResourceDeploymentOperation.Apply,
                "KubernetesApplyFailed",
                "private-native-message",
                true,
                2,
                DateTime.UtcNow,
                retryAt));
        var applied = await RegisterAsync(group, "pole/redis", "applied");
        await DeployAsync(group, "pole/redis", applied, new AppliedResourceDeploymentState(1, DateTime.UtcNow));
        var without = await RegisterAsync(group, "pole/secret", "without");
        // The same resource ID in another tenant says nothing about this one.
        await Fixture.DbContext.InsertResourceDeploymentAsync(
            ObjectId.GenerateNewId().ToString(),
            ResourceTypeId.Create("pole/secret"),
            without,
            group.Id);

        var (items, body) = await ReadAsync(group.Id);

        var state = items[failed];
        Assert.Equal(deployment.Id, state.GetProperty("deploymentId").GetString());
        Assert.Equal(deployment.IsolationScopeId, state.GetProperty("isolationScopeId").GetString());
        Assert.Equal("Failed", state.GetProperty("status").GetString());
        Assert.Equal("Apply", state.GetProperty("desiredOperation").GetString());
        Assert.Equal("KubernetesApplyFailed", state.GetProperty("failureCode").GetString());
        Assert.Equal(1, state.GetProperty("desiredGeneration").GetInt64());
        Assert.Equal(0, state.GetProperty("observedGeneration").GetInt64());
        Assert.Equal(2, state.GetProperty("failedAttempts").GetInt32());
        Assert.True(state.GetProperty("retryable").GetBoolean());
        Assert.Equal(retryAt, state.GetProperty("retryNotBeforeUtc").GetDateTime().ToUniversalTime());
        Assert.Equal("Applied", items[applied].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, items[without].ValueKind);
        Assert.DoesNotContain("target", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(TestData.DefaultDeploymentTargetId, body);
        Assert.DoesNotContain("private-native-message", body);
        Assert.DoesNotContain(deployment.ResolvedPlacement.KubernetesNamespace, body);
    }

    [Fact]
    public async Task Without_the_permission_for_deployments_the_resources_have_no_state()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var id = await RegisterAsync(group, "pole/web-service", "service");
        await DeployAsync(group, "pole/web-service", id, new AppliedResourceDeploymentState(1, DateTime.UtcNow));

        mayReadDeployments = false;
        var (items, _) = await ReadAsync(group.Id);
        Assert.Equal(JsonValueKind.Null, Assert.Single(items).Value.ValueKind);

        mayReadDeployments = true;
        Assert.Equal(JsonValueKind.Object, Assert.Single((await ReadAsync(group.Id)).Items).Value.ValueKind);
    }

    [Fact]
    public async Task A_page_has_at_most_200_resources()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());

        using var response
            = await Client.GetAsync($"/api/v1/resource-groups/{group.Id}/resources?pageNumber=1&pageSize=201");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private async Task<string> RegisterAsync(
        ResourceGroup group,
        string type,
        string name)
    {
        var id = ObjectId.GenerateNewId().ToString();
        await Fixture.DbContext.ResourceRegistrations.InsertOneAsync(
            ResourceRegistrationFactory.Create(
                group.TenantId,
                group.Id,
                ResourceTypeId.Create(type),
                id,
                name,
                null,
                new ResourceRegistrationFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow)));
        return id;
    }

    private async Task<ResourceDeployment> DeployAsync(
        ResourceGroup group,
        string type,
        string resourceId,
        ResourceDeploymentState state)
    {
        var deployment = await Fixture.DbContext.InsertResourceDeploymentAsync(
            group.TenantId,
            ResourceTypeId.Create(type),
            resourceId,
            group.Id);
        await Fixture.DbContext.ResourceDeployments.UpdateOneAsync(
            item => item.Id == deployment.Id,
            Builders<ResourceDeployment>.Update.Set(item => item.State, state));
        return deployment;
    }

    private async Task<(IReadOnlyDictionary<string, JsonElement> Items, string Body)> ReadAsync(string groupId)
    {
        using var response
            = await Client.GetAsync($"/api/v1/resource-groups/{groupId}/resources?pageNumber=1&pageSize=200");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return (
            document.RootElement
                .GetProperty("items")
                .EnumerateArray()
                .ToDictionary(
                    item => item.GetProperty("resourceId").GetString()!,
                    item => item.GetProperty("deployment").Clone()), body);
    }

    /// <summary>Every built-in role reads deployments, so a role without that permission is only possible here.</summary>
    private sealed class Evaluator(
        ITenantPermissionEvaluator production,
        Func<bool> mayReadDeployments
    ) : ITenantPermissionEvaluator
    {
        public TenantReadScope ReadScope => production.ReadScope;

        public bool Has(string permissionId) => production.Has(permissionId);

        public bool Has(string permissionId, string resourceGroupId) =>
            (permissionId != ResourceDeploymentReadPermission.Id || mayReadDeployments()) &&
            production.Has(permissionId, resourceGroupId);

        public TenantReadScope ReadScopeFor(string permissionId) => production.ReadScopeFor(permissionId);

        public TenantReadScope ReadScopeFor(ITenantReadScopedOperation operation) => production.ReadScopeFor(operation);
    }
}
