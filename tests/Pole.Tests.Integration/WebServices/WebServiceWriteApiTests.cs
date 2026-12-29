// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

/// <summary>What the requests by name add to the commands: the version, the confirmation and the answers.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class WebServiceWriteApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string Name = "written";
    private const string Address = $"/api/v1/web-services/{Name}";

    private string groupId = "";
    private UpdateWebServiceRequestBody saved = null!;

    [Fact]
    public async Task An_open_form_survives_a_release_and_a_build_but_not_another_change()
    {
        var id = await CreateAsync();
        var opened = await VersionAsync(id);

        // Neither a redeploy nor the image of a finished build changes what the form holds.
        using (var redeployed = await Client.PostAsync($"{Address}/redeploy?expectedRevision=1", null))
            Assert.Equal(HttpStatusCode.Accepted, redeployed.StatusCode);
        await DeliverImageAsync(id);
        var form = saved with { Spec = saved.Spec with { Image = null }, Replicas = saved.Replicas + 1 };
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(HttpMethod.Put, Address, opened, form)).Status);

        var before = await ServiceAsync(id);
        var late = form with { Replicas = form.Replicas + 1 };
        foreach (var method in new[] { HttpMethod.Put, HttpMethod.Delete })
        {
            var refused = await SendAsync(method, Address, opened, method == HttpMethod.Put ? late : null);
            Assert.Equal(
                (HttpStatusCode.PreconditionFailed, "web-services.revision-changed"),
                (refused.Status, refused.Code));
        }

        Assert.Equal(before.ActiveRevision, (await ServiceAsync(id)).ActiveRevision);
        Assert.IsNotType<DeletingWebServiceLifecycle>((await ServiceAsync(id)).Lifecycle);
        var current = await VersionAsync(id);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(HttpMethod.Put, Address, current, late)).Status);
        current = await VersionAsync(id);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(HttpMethod.Delete, Address, current)).Status);
    }

    [Fact]
    public async Task The_version_of_another_service_with_the_name_is_refused()
    {
        var id = await CreateAsync();
        var version = await VersionAsync(id);
        var other = version.Replace(id, ObjectId.GenerateNewId().ToString(), StringComparison.Ordinal);
        var change = saved with { Replicas = saved.Replicas + 1 };

        Assert.Equal(
            HttpStatusCode.PreconditionFailed,
            (await SendAsync(HttpMethod.Put, Address, other, change)).Status);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await SendAsync(HttpMethod.Delete, Address, other)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(HttpMethod.Put, Address, version, change)).Status);
    }

    [Fact]
    public async Task A_refused_change_names_its_field_and_stores_nothing()
    {
        var id = await CreateAsync();
        var before = await ServiceAsync(id);

        var profile = await SaveAsync(saved with { Placement = new UpdateWebServicePlacement("missing") });
        Assert.Equal(
            (HttpStatusCode.UnprocessableEntity, "web-services.reference-unavailable"),
            (profile.Status, profile.Code));
        Assert.Equal("placement.computeProfile", profile.Field("field"));
        Assert.Equal("missing", profile.Field("name"));

        var withoutImage = saved with { Spec = saved.Spec with { Image = null } };
        var required = await SaveAsync(withoutImage);
        Assert.Equal((HttpStatusCode.BadRequest, "web-services.image-required"), (required.Status, required.Code));
        Assert.Equal(before.ActiveRevision, (await ServiceAsync(id)).ActiveRevision);

        await DeliverImageAsync(id);
        var named = await SaveAsync(saved);
        Assert.Equal((HttpStatusCode.BadRequest, "web-services.image-comes-from-build"), (named.Status, named.Code));
        Assert.Equal(HttpStatusCode.Accepted, (await SaveAsync(withoutImage)).Status);
    }

    [Fact]
    public async Task A_change_without_connections_keeps_them_and_cannot_reuse_their_variables()
    {
        var id = await CreateAsync();
        await UpdateServiceAsync(
            id,
            Builders<WebService>.Update.Set(
                item => item.Spec.Config.ConnectionEnvironmentReferences,
                ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty.Add(
                    "CACHE_HOST",
                    new ConnectionEnvironmentReference(ObjectId.GenerateNewId().ToString(), "Host", null))));
        var kept = saved with
        {
            Spec = saved.Spec with { Config = saved.Spec.Config with { ConnectionEnvironmentReferences = null } },
        };

        var refused = await SaveAsync(WithVariable("CACHE_HOST"));
        Assert.Equal(
            (HttpStatusCode.BadRequest, "web-services.kept-connection-conflict"),
            (refused.Status, refused.Code));
        Assert.Equal("CACHE_HOST", refused.Field("environmentVariable"));

        // The same request is accepted when the service does not use the connection.
        await UpdateServiceAsync(
            id,
            Builders<WebService>.Update.Set(
                item => item.Spec.Config.ConnectionEnvironmentReferences,
                ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty));
        Assert.Equal(HttpStatusCode.Accepted, (await SaveAsync(WithVariable("CACHE_HOST"))).Status);

        UpdateWebServiceRequestBody WithVariable(string variable) => kept with
        {
            Spec = kept.Spec with
            {
                Config = kept.Spec.Config with
                {
                    EnvironmentVariables = kept.Spec.Config.EnvironmentVariables.SetItem(variable, "literal"),
                },
            },
        };
    }

    [Fact]
    public async Task A_deletion_confirms_exactly_the_connections_that_the_service_has()
    {
        var id = await CreateAsync();
        await ConnectAsync(id, "first-link");
        var first = await DeletionAsync();
        Assert.Equal("first-link", Assert.Single(first.Visible).Name);
        await ConnectAsync(id, "second-link");
        var both = await DeletionAsync();
        Assert.Equal(["first-link", "second-link"], both.Visible.Select(item => item.Name).Order());

        foreach (var outdated in new[] { Address, $"{Address}?confirmedConnections={first.Confirmation}" })
        {
            var refused = await SendAsync(HttpMethod.Delete, outdated, await VersionAsync(id));
            Assert.Equal(
                (HttpStatusCode.Conflict, "web-services.connections-not-confirmed"),
                (refused.Status, refused.Code));
        }

        Assert.IsNotType<DeletingWebServiceLifecycle>((await ServiceAsync(id)).Lifecycle);
        var accepted = await SendAsync(
            HttpMethod.Delete,
            $"{Address}?confirmedConnections={both.Confirmation}",
            await VersionAsync(id));
        Assert.Equal(HttpStatusCode.Accepted, accepted.Status);
        Assert.IsType<DeletingWebServiceLifecycle>((await ServiceAsync(id)).Lifecycle);

        async Task<ResourceDeletionConnections> DeletionAsync() =>
            (await Client.GetFromJsonAsync<ResourceDeletionConnections>($"{Address}/deletion"))!;
    }

    private async Task<string> CreateAsync()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        groupId = group.Id;
        var body = Data.CreateWebServiceRequest(group.Name, Name).Body;
        using var response = await Client.PostAsJsonAsync("/api/v1/web-services", body);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        saved = new UpdateWebServiceRequestBody(body.Spec, body.Tags, body.Exposure, body.Replicas);
        return (await response.Content.ReadFromJsonAsync<CreateWebServiceResponse>())!.Id;
    }

    private async Task<string> ConnectAsync(string serviceId, string name) =>
        (await Fixture.Database.InsertResourceConnectionAsync(
            Data.TenantId,
            name,
            serviceId,
            groupId,
            ObjectId.GenerateNewId().ToString(),
            groupId)).Id;

    private Task DeliverImageAsync(string id) => UpdateServiceAsync(
        id,
        Builders<WebService>.Update.Set(
            item => item.Spec.Image,
            DeliveredSourceBuildImage.Create(
                ObjectId.GenerateNewId().ToString(),
                new ImageInfo("registry.test", "tenant/application", "built", "pull"),
                "sha256:" + new string('d', 64),
                ObjectId.GenerateNewId().ToString(),
                1)));

    private async Task UpdateServiceAsync(string id, UpdateDefinition<WebService> update) => Assert.Equal(
        1,
        (await Fixture.Database.WebServices().UpdateOneAsync(item => item.Id == id, update)).ModifiedCount);

    private Task<WebService> ServiceAsync(string id) =>
        Fixture.Database.WebServices().Find(item => item.Id == id).SingleAsync();

    private async Task<string> VersionAsync(string id)
    {
        using var response = await Client.GetAsync($"/api/v1/web-services/{id}");
        response.EnsureSuccessStatusCode();
        return response.Headers.ETag!.ToString();
    }

    private Task<Answer> SaveAsync(UpdateWebServiceRequestBody body) => SendAsync(HttpMethod.Put, Address, null, body);

    private async Task<Answer> SendAsync(
        HttpMethod method,
        string address,
        string? version,
        UpdateWebServiceRequestBody? body = null)
    {
        using var request = new HttpRequestMessage(method, address);
        if (version is not null)
            request.Headers.TryAddWithoutValidation("If-Match", version);
        if (body is not null)
            request.Content = System.Net.Http.Json.JsonContent.Create(body);
        using var response = await Client.SendAsync(request);
        var content = await response.Content.ReadAsStringAsync();
        return new Answer(
            response.StatusCode,
            content.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(content));
    }

    private sealed record Answer(
        HttpStatusCode Status,
        JsonElement Body
    )
    {
        public string? Code => Field("code");

        public string? Field(string name) =>
            Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty(name, out var value)
                ? value.GetString()
                : null;
    }
}
