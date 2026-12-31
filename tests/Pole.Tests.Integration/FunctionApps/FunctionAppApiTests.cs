// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class FunctionAppApiTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    [Fact]
    public async Task Http_api_round_trips_polymorphic_trigger_contract()
    {
        var groupResponse = await Client.PostAsJsonAsync(
            "/api/v1/resource-groups/",
            Data.CreateResourceGroupRequest("function-api").Body);
        var group = await groupResponse.Content.ReadFromJsonAsync<ResourceGroupResponse>();
        Assert.NotNull(group);

        var createResponse = await Client.PostAsJsonAsync(
            "/api/v1/function-apps/",
            new CreateFunctionAppRequestBody(
                "api-functions",
                $"api-functions-{Data.TenantId}",
                group.Name,
                RevisionRequest(),
                ["api"]));

        Assert.Equal(HttpStatusCode.Accepted, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateFunctionAppResponse>();
        Assert.NotNull(created);

        var getResponse = await Client.GetAsync($"/api/v1/function-apps/{created.FunctionAppId}");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var details = await getResponse.Content.ReadFromJsonAsync<FunctionAppDetailsDto>();
        Assert.NotNull(details);
        Assert.Null(details.PublicUrl);
        Assert.Equal(created.RevisionId, details.FunctionApp.PendingRevisionId);
        Assert.IsType<HttpFunctionTriggerSpec>(details.PendingRevision!.Spec.Handlers[0].Trigger);
        Assert.IsType<TimerFunctionTriggerSpec>(details.PendingRevision.Spec.Handlers[1].Trigger);
    }

    [Fact]
    public async Task Version_counts_accepted_changes_and_not_the_progress_of_a_revision()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        using var createResponse = await Client.PostAsJsonAsync(
            "/api/v1/function-apps/",
            new CreateFunctionAppRequestBody(
                "versioned",
                $"versioned-{Data.TenantId}",
                group.Name,
                RevisionRequest(),
                []));
        var created = (await createResponse.Content.ReadFromJsonAsync<CreateFunctionAppResponse>())!;
        var app = $"/api/v1/function-apps/{created.FunctionAppId}";
        await AssertVersionAsync(1);

        await PromoteAsync(created.RevisionId);
        await AssertVersionAsync(1);

        using var updateResponse = await Client.PutAsJsonAsync(
            "/api/v1/function-apps/versioned",
            new UpdateFunctionAppRequestBody(
                (RevisionRequest() with
                {
                    Image = new FunctionImageRequest("registry.example", "team/functions", "v2"),
                }),
                []));
        Assert.Equal(HttpStatusCode.Accepted, updateResponse.StatusCode);
        var updated = (await updateResponse.Content.ReadFromJsonAsync<UpdateFunctionAppResponse>())!;
        await AssertVersionAsync(2);

        await FailAsync(updated.RevisionId);
        await AssertVersionAsync(2);
        var releases = await Client.GetFromJsonAsync<JsonElement>($"{app}/revisions");
        var failure = releases.EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == updated.RevisionId)
            .GetProperty("status")
            .GetProperty("failure");
        Assert.Equal("ErrImagePull", failure.GetProperty("reason").GetString());

        async Task AssertVersionAsync(int revision)
        {
            using var response = await Client.GetAsync(app);
            Assert.Equal($"\"{created.FunctionAppId}.{revision}\"", response.Headers.ETag!.ToString());
            var details = (await response.Content.ReadFromJsonAsync<FunctionAppDetailsDto>())!;
            Assert.Equal(revision, details.FunctionApp.Revision);
        }

        async Task PromoteAsync(string revisionId)
        {
            using var scope = ApiServices.CreateScope();
            (await scope.ServiceProvider.GetRequiredService<MarkFunctionRevisionReady>()(
                Data.TenantId,
                created.FunctionAppId,
                revisionId)).RequireLifecycleSuccess();
            (await scope.ServiceProvider.GetRequiredService<PromoteFunctionRevision>()(
                Data.TenantId,
                created.FunctionAppId,
                revisionId)).RequireLifecycleSuccess();
        }

        async Task FailAsync(string revisionId)
        {
            using var scope = ApiServices.CreateScope();
            (await scope.ServiceProvider.GetRequiredService<FailFunctionRevision>()(
                Data.TenantId,
                created.FunctionAppId,
                revisionId,
                new FunctionRevisionFailure("activation", "Too late.", "ErrImagePull"))).RequireLifecycleSuccess();
        }
    }

    [Fact]
    public async Task Version_of_an_app_without_a_revision_is_zero()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var app = await Fixture.Database.InsertPreparedFunctionAppAsync(Data.TenantId, group.Id, "prepared");

        using var response = await Client.GetAsync($"/api/v1/function-apps/{app.Id}");

        Assert.Equal($"\"{app.Id}.0\"", response.Headers.ETag!.ToString());
        Assert.Equal(0, (await response.Content.ReadFromJsonAsync<FunctionAppDetailsDto>())!.FunctionApp.Revision);
    }

    [Fact]
    public async Task Create_rejects_overlapping_http_routes()
    {
        var groupResponse = await Client.PostAsJsonAsync(
            "/api/v1/resource-groups/",
            Data.CreateResourceGroupRequest("function-validation").Body);
        var group = await groupResponse.Content.ReadFromJsonAsync<ResourceGroupResponse>();
        Assert.NotNull(group);
        var spec = RevisionRequest() with
        {
            Handlers =
            [
                new FunctionHandlerRequest(
                    "first",
                    1,
                    new HttpFunctionTriggerRequest("orders/{id}", ["POST"], FunctionExposure.Internal)),
                new FunctionHandlerRequest(
                    "second",
                    1,
                    new HttpFunctionTriggerRequest("orders/{orderId}", ["post"], FunctionExposure.Public)),
            ],
        };

        var response = await Client.PostAsJsonAsync(
            "/api/v1/function-apps/",
            new CreateFunctionAppRequestBody(
                "invalid-functions",
                $"invalid-functions-{Data.TenantId}",
                group.Name,
                spec,
                []));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_returns_validation_problem_for_null_nested_spec()
    {
        var groupResponse = await Client.PostAsJsonAsync(
            "/api/v1/resource-groups/",
            Data.CreateResourceGroupRequest("function-null-validation").Body);
        var group = await groupResponse.Content.ReadFromJsonAsync<ResourceGroupResponse>();
        Assert.NotNull(group);
        var invalidSpec = RevisionRequest() with { Image = null! };

        var response = await Client.PostAsJsonAsync(
            "/api/v1/function-apps/",
            new CreateFunctionAppRequestBody(
                "null-functions",
                $"null-functions-{Data.TenantId}",
                group.Name,
                invalidSpec,
                []));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Missing_resource_deployment_maps_to_conflict_for_delete()
    {
        var groupResponse = await Client.PostAsJsonAsync(
            "/api/v1/resource-groups/",
            Data.CreateResourceGroupRequest("function-missing").Body);
        Assert.Equal(HttpStatusCode.Created, groupResponse.StatusCode);
        var group = await groupResponse.Content.ReadFromJsonAsync<ResourceGroupResponse>();
        Assert.NotNull(group);
        var createResponse = await Client.PostAsJsonAsync(
            "/api/v1/function-apps/",
            new CreateFunctionAppRequestBody(
                "missing-deployment-functions",
                $"missing-deployment-functions-{Data.TenantId}",
                group.Name,
                RevisionRequest(),
                []));
        Assert.True(
            createResponse.StatusCode == HttpStatusCode.Accepted,
            await createResponse.Content.ReadAsStringAsync());
        var created = await createResponse.Content.ReadFromJsonAsync<CreateFunctionAppResponse>();
        Assert.NotNull(created);

        await Fixture.DbContext.ResourceDeployments.DeleteManyAsync(deployment =>
            deployment.ResourceId == created.FunctionAppId);

        var response = await Client.DeleteAsync("/api/v1/function-apps/missing-deployment-functions");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("function-apps.resource-deployment.missing", problem.RootElement.GetProperty("code").GetString());
    }

    private static FunctionAppSpec RevisionRequest() => new(
        new FunctionImageRequest("registry.example", "team/functions", "v1"),
        new FunctionAppConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretKey>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
        [
            new FunctionHandlerRequest(
                "webhook",
                4,
                new HttpFunctionTriggerRequest("orders/{id}", ["POST"], FunctionExposure.Public)),
            new FunctionHandlerRequest(
                "cleanup",
                1,
                new TimerFunctionTriggerRequest(
                    "*/5 * * * *",
                    TimerConcurrencyPolicy.Forbid,
                    TimerMisfirePolicy.FireOnce,
                    new FunctionRetryPolicy(3, [5, 30]))),
        ]);

    private sealed record ResourceGroupResponse(
        string Id,
        string Name
    );
}
