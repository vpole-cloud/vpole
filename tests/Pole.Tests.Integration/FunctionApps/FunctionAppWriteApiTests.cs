// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Domain;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

/// <summary>A user changes and deletes an app by its name, over HTTP.</summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class FunctionAppWriteApiTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string Route = "/api/v1/function-apps";
    private const string App = "orders";
    private const string Token = "orders-token";

    /// <summary>What a read shows can be sent back: the console and scripts read, edit and save.</summary>
    [Fact]
    public async Task A_read_names_the_Secrets_as_a_change_takes_them()
    {
        var id = await CreateAsync();
        await BindTokenAsync();
        await FailPendingAsync(id);
        var body = Body("v2");
        body["spec"]!["configuration"]!["secretReferences"]!["TOKEN"] = Reference(Token);
        await AssertAcceptedAsync(await PutAsync(body));

        var (details, _) = await ReadAsync(id);
        var shown = details["pendingRevision"]!["spec"]!["configuration"]!["secretReferences"]!["TOKEN"]!;
        var secretId = shown["secretId"]!.GetValue<string>();
        Assert.Equal((Token, "token"), (shown["secret"]!.GetValue<string>(), shown["key"]!.GetValue<string>()));
        Assert.Equal(["key", "secret", "secretId"], shown.AsObject().Select(item => item.Key).Order());
        Assert.Equal(new[] { Token, null }, await SecretsOfRevisionsAsync(id));

        await FailPendingAsync(id);
        body = Body("v3");
        body["spec"]!["configuration"]!["secretReferences"]!["TOKEN"] = Reference(shown["secret"]!.GetValue<string>());
        await AssertAcceptedAsync(await PutAsync(body));

        // A Secret that is gone, or that belongs to another tenant, has no name here.
        var secrets = Fixture.Database.GetCollection<Secret>("Secrets");
        await secrets.UpdateOneAsync(
            item => item.Id == secretId,
            Builders<Secret>.Update.Set(item => item.TenantId, ObjectId.GenerateNewId().ToString()));
        Assert.Equal(new string?[] { null, null, null }, await SecretsOfRevisionsAsync(id));
        (details, _) = await ReadAsync(id);
        shown = details["pendingRevision"]!["spec"]!["configuration"]!["secretReferences"]!["TOKEN"]!;
        Assert.Equal(secretId, shown["secretId"]!.GetValue<string>());
        Assert.Null(shown["secret"]);
    }

    [Fact]
    public async Task Only_the_version_of_the_read_is_changed_and_deleted()
    {
        var id = await CreateAsync();
        var (_, version) = await ReadAsync(id);
        await FailPendingAsync(id);
        await AssertAcceptedAsync(await PutAsync(Body("v2"), version));
        await FailPendingAsync(id);

        await AssertProblemAsync(
            await PutAsync(Body("v3"), version),
            HttpStatusCode.PreconditionFailed,
            "function-apps.version-changed");
        await AssertProblemAsync(
            await DeleteAsync(ifMatch: version),
            HttpStatusCode.PreconditionFailed,
            "function-apps.version-changed");

        (_, version) = await ReadAsync(id);
        await AssertAcceptedAsync(await DeleteAsync(ifMatch: version));
        // A repeated deletion gets the same answer, and a change of the app comes too late.
        await AssertAcceptedAsync(await DeleteAsync(ifMatch: version));
        await AssertProblemAsync(await PutAsync(Body("v3")), HttpStatusCode.Conflict, "function-apps.not-enabled");
    }

    [Fact]
    public async Task Equal_values_answer_with_the_current_revision()
    {
        var id = await CreateAsync();
        await PromotePendingAsync(id);
        var (details, version) = await ReadAsync(id);

        var saved = await AssertAcceptedAsync(await PutAsync(Body("v1"), version));

        var active = details["activeRevision"]!;
        Assert.Equal(active["id"]!.GetValue<string>(), saved["revisionId"]!.GetValue<string>());
        Assert.Equal(active["revisionNumber"]!.GetValue<int>(), saved["revisionNumber"]!.GetValue<int>());
        Assert.NotNull(saved["placement"]);
        Assert.Equal(version, (await ReadAsync(id)).Version);
    }

    [Fact]
    public async Task A_change_waits_until_the_pending_revision_is_settled()
    {
        var id = await CreateAsync();

        await AssertProblemAsync(
            await PutAsync(Body("v2")),
            HttpStatusCode.Conflict,
            "function-apps.pending-revision.exists");

        await FailPendingAsync(id);
        await AssertAcceptedAsync(await PutAsync(Body("v2")));
    }

    [Fact]
    public async Task A_name_that_nobody_can_use_is_refused()
    {
        var id = await CreateAsync();
        await FailPendingAsync(id);
        var secret = Body("v2");
        secret["spec"]!["configuration"]!["secretReferences"]!["TOKEN"] = Reference("absent");
        var profile = Body("v2");
        profile["placement"] = new JsonObject { ["computeProfile"] = "absent" };

        await AssertProblemAsync(await PutAsync(secret), HttpStatusCode.NotFound, "secrets.not-found");
        var problem = await AssertProblemAsync(
            await PutAsync(profile),
            HttpStatusCode.UnprocessableEntity,
            "function-apps.reference-unavailable");
        Assert.Equal(
            ("placement.computeProfile", "absent"),
            (problem["field"]!.GetValue<string>(), problem["name"]!.GetValue<string>()));
        await AssertProblemAsync(
            await PutAsync(Body("v2"), name: "absent"),
            HttpStatusCode.NotFound,
            "function-apps.not-found");
        await AssertProblemAsync(await DeleteAsync("absent"), HttpStatusCode.NotFound, "function-apps.not-found");
        // The ID is not a second address of the app.
        await AssertProblemAsync(
            await PutAsync(Body("v2"), name: id),
            HttpStatusCode.NotFound,
            "function-apps.not-found");

        await AssertAcceptedAsync(await PutAsync(Body("v2")));
    }

    [Theory]
    [InlineData("secretId")]
    [InlineData("image")]
    [InlineData("handler")]
    [InlineData("trigger")]
    [InlineData("requests")]
    [InlineData("scaling")]
    public async Task An_unknown_field_is_refused_at_every_depth(string place)
    {
        var id = await CreateAsync();
        await FailPendingAsync(id);
        await BindTokenAsync();
        var body = Body("v2");
        var spec = body["spec"]!;
        var target = place switch
        {
            "image" => spec["image"]!,
            "handler" => spec["handlers"]![0]!,
            "trigger" => spec["handlers"]![0]!["trigger"]!,
            "requests" => spec["resources"]!["requests"]!,
            "scaling" => spec["scaling"]!,
            _ => spec["configuration"]!["secretReferences"]!["TOKEN"] = Reference(Token),
        };
        target["secretId"] = "507f1f77bcf86cd799439011";

        using var refused = await PutAsync(body);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.True(target.AsObject().Remove("secretId"));
        await AssertAcceptedAsync(await PutAsync(body));
    }

    [Fact]
    public async Task A_creation_that_nobody_can_use_is_refused()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var taken = Creation(group.Name, "taken");
        await AssertAcceptedAsync(await PostAsync(taken));

        var name = Creation(group.Name, "taken");
        name["functionRoute"] = "another-route";
        await AssertProblemAsync(await PostAsync(name), HttpStatusCode.Conflict, "function-apps.name-already-exists");
        var route = Creation(group.Name, App);
        route["functionRoute"] = taken["functionRoute"]!.DeepClone();
        await AssertProblemAsync(await PostAsync(route), HttpStatusCode.Conflict, "function-apps.route-already-exists");
        await AssertProblemAsync(
            await PostAsync(Creation("absent", App)),
            HttpStatusCode.NotFound,
            "resource-groups.not-found");
        var secret = Creation(group.Name, App);
        secret["spec"]!["configuration"]!["secretReferences"]!["TOKEN"] = Reference("absent");
        await AssertProblemAsync(await PostAsync(secret), HttpStatusCode.NotFound, "secrets.not-found");
        foreach (var field in new[] { "isolationScope", "computeProfile" })
        {
            var placement = Creation(group.Name, App);
            placement["placement"] = new JsonObject { [field] = "absent" };
            var problem = await AssertProblemAsync(
                await PostAsync(placement),
                HttpStatusCode.UnprocessableEntity,
                "function-apps.reference-unavailable");
            Assert.Equal(
                ($"placement.{field}", "absent"),
                (problem["field"]!.GetValue<string>(), problem["name"]!.GetValue<string>()));
        }

        foreach (var (field, value) in new[]
                     { ("name", "Orders"), ("functionRoute", "api"), ("resourceGroupId", group.Id) })
        {
            var invalid = Creation(group.Name, App);
            invalid[field] = value;
            using var refused = await PostAsync(invalid);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        await AssertAcceptedAsync(await PostAsync(Creation(group.Name, App)));
    }

    [Fact]
    public async Task A_deletion_confirms_the_connections_that_it_removes()
    {
        var id = await CreateAsync();
        var group = await Fixture.DbContext.ResourceGroups.Find(item => item.TenantId == Data.TenantId).FirstAsync();
        await Fixture.Database.InsertResourceConnectionAsync(
            Data.TenantId,
            "orders-cache",
            id,
            group.Id,
            ObjectId.GenerateNewId().ToString(),
            group.Id,
            sourceType: FunctionResourceDeployment.ResourceType.Value);

        using var read = await Client.GetAsync($"{Route}/{App}/deletion");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var deletion = JsonNode.Parse(await read.Content.ReadAsStringAsync())!;
        Assert.Equal("orders-cache", Assert.Single(deletion["visible"]!.AsArray())!["name"]!.GetValue<string>());

        foreach (var confirmation in new[] { null, "outdated" })
            await AssertProblemAsync(
                await DeleteAsync(confirmation: confirmation),
                HttpStatusCode.Conflict,
                "function-apps.connections-not-confirmed");
        await AssertAcceptedAsync(await DeleteAsync(confirmation: deletion["confirmation"]!.GetValue<string>()));
        Assert.Equal(
            FunctionAppDesiredState.Deleting,
            (await Fixture.DbContext.FunctionApps.Find(item => item.Id == id).SingleAsync()).DesiredState);
    }

    [Fact]
    public async Task A_redeploy_repeats_the_version_of_the_read_once()
    {
        var id = await CreateAsync();
        await AssertProblemAsync(
            await RedeployAsync(),
            HttpStatusCode.Conflict,
            "function-apps.pending-revision.exists");
        await FailPendingAsync(id);
        var (_, version) = await ReadAsync(id);

        var redeployed = await AssertAcceptedAsync(await RedeployAsync(version));

        var (details, _) = await ReadAsync(id);
        Assert.Equal(
            (id, 2),
            (redeployed["functionAppId"]!.GetValue<string>(), redeployed["revisionNumber"]!.GetValue<int>()));
        Assert.Equal(
            details["pendingRevision"]!["id"]!.GetValue<string>(),
            redeployed["revisionId"]!.GetValue<string>());
        await FailPendingAsync(id);
        await AssertProblemAsync(
            await RedeployAsync(version),
            HttpStatusCode.PreconditionFailed,
            "function-apps.version-changed");
        using var absent = await RedeployAsync(name: "absent");
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
    }

    private async Task<string> CreateAsync()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = await AssertAcceptedAsync(await PostAsync(Creation(group.Name, App)));
        return created["functionAppId"]!.GetValue<string>();
    }

    private JsonObject Creation(string group, string name)
    {
        var body = Body("v1");
        body["name"] = name;
        body["functionRoute"] = $"{name}-{Data.TenantId}";
        body["resourceGroup"] = group;
        return body;
    }

    private Task<HttpResponseMessage> PostAsync(JsonNode body) => Client.PostAsJsonAsync($"{Route}/", body);

    private async Task BindTokenAsync()
    {
        var group = await Fixture.DbContext.ResourceGroups.Find(item => item.TenantId == Data.TenantId).FirstAsync();
        using var secret = await Client.PostAsJsonAsync(
            "/api/v1/secrets/",
            new
            {
                name = Token,
                resourceGroup = group.Name,
                purpose = "",
                values = new { token = "secret-value" },
            });
        Assert.True(secret.IsSuccessStatusCode, await secret.Content.ReadAsStringAsync());
        using var binding = await Client.PostAsJsonAsync(
            $"/api/v1/secrets/{Token}/bindings",
            new
            {
                name = App,
                consumer = new { kind = "FunctionApp", name = App },
                keyMappings = new { },
            });
        Assert.True(binding.IsSuccessStatusCode, await binding.Content.ReadAsStringAsync());
    }

    private async Task FailPendingAsync(string id)
    {
        var app = await Fixture.DbContext.FunctionApps.Find(item => item.Id == id).SingleAsync();
        using var scope = ApiServices.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<FailFunctionRevision>()(
            app.TenantId,
            app.Id,
            app.PendingRevisionId!,
            new FunctionRevisionFailure("image-pull", "Image unavailable", Reason: null))).RequireLifecycleSuccess();
    }

    private async Task PromotePendingAsync(string id)
    {
        var app = await Fixture.DbContext.FunctionApps.Find(item => item.Id == id).SingleAsync();
        using var scope = ApiServices.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<MarkFunctionRevisionReady>()(
            app.TenantId,
            app.Id,
            app.PendingRevisionId!)).RequireLifecycleSuccess();
        (await scope.ServiceProvider.GetRequiredService<PromoteFunctionRevision>()(
            app.TenantId,
            app.Id,
            app.PendingRevisionId!)).RequireLifecycleSuccess();
    }

    private async Task<(JsonNode Details, string Version)> ReadAsync(string id)
    {
        using var response = await Client.GetAsync($"{Route}/{id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (JsonNode.Parse(await response.Content.ReadAsStringAsync())!, response.Headers.ETag!.ToString());
    }

    /// <summary>The name of the Secret in TOKEN of every revision, newest first.</summary>
    private async Task<string?[]> SecretsOfRevisionsAsync(string id)
    {
        using var response = await Client.GetAsync($"{Route}/{id}/revisions");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray()
            .OrderByDescending(revision => revision!["revisionNumber"]!.GetValue<int>())
            .Select(revision => revision!["spec"]!["configuration"]!["secretReferences"]!["TOKEN"]?["secret"]
                ?.GetValue<string>())
            .ToArray();
    }

    private Task<HttpResponseMessage> PutAsync(
        JsonNode body,
        string? ifMatch = null,
        string name = App) => SendAsync(HttpMethod.Put, $"{Route}/{name}", ifMatch, body);

    private Task<HttpResponseMessage> RedeployAsync(string? ifMatch = null, string name = App) =>
        SendAsync(HttpMethod.Post, $"{Route}/{name}/redeploy", ifMatch);

    private Task<HttpResponseMessage> DeleteAsync(
        string name = App,
        string? confirmation = null,
        string? ifMatch = null) => SendAsync(
        HttpMethod.Delete,
        $"{Route}/{name}" + (confirmation is null ? "" : $"?confirmedConnections={confirmation}"),
        ifMatch);

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string route,
        string? ifMatch,
        JsonNode? body = null)
    {
        using var request = new HttpRequestMessage(method, route);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation(ResourceETag.IfMatch, ifMatch);
        return await Client.SendAsync(request);
    }

    private static async Task<JsonNode> AssertAcceptedAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, body);
            return JsonNode.Parse(body)!;
        }
    }

    private static async Task<JsonNode> AssertProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string code)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == status, $"{(int)response.StatusCode} {body}");
            var problem = JsonNode.Parse(body)!;
            Assert.Equal(code, problem["code"]!.GetValue<string>());
            return problem;
        }
    }

    private static JsonObject Reference(string secret) => new() { ["secret"] = secret, ["key"] = "token" };

    private static JsonObject Body(string tag) => JsonNode.Parse(
        $$"""
          {
            "tags": [],
            "spec": {
              "image": { "server": "registry.example", "name": "team/functions", "tag": "{{tag}}" },
              "configuration": { "environmentVariables": {}, "secretReferences": {} },
              "resources": {
                "requests": { "cpuMillis": 100, "memoryMi": 128 },
                "limits": { "cpuMillis": 500, "memoryMi": 512 }
              },
              "scaling": {
                "minInstances": 0,
                "maxInstances": 5,
                "targetConcurrencyPerInstance": 4,
                "maxConcurrencyPerInstance": 8,
                "scaleDownDelaySeconds": 60,
                "activationTimeoutSeconds": 30
              },
              "handlers": [
                {
                  "name": "webhook",
                  "maxConcurrencyPerInstance": 4,
                  "trigger": { "type": "http", "route": "orders", "methods": ["POST"], "exposure": "Internal" }
                }
              ]
            }
          }
          """)!.AsObject();
}
