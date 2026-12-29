// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Request;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     A connection hands its destination's values to the service, so a service starts to use one only when the caller
///     reads both of the connection's groups. The services here have no deployment: a request that passes
///     authorization ends with <c>web-services.no-active-deployments</c>.
/// </summary>
[Collection(IntegrationTestCollection.Tenant3)]
public sealed class WebServiceConnectionUseScopeTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string ConnectionNotFound = "resource-connections.not-found";
    private const string NameRequired = "web-services.connection-name-required";
    private const string Authorized = "web-services.no-active-deployments";
    private const long OldRevision = 1;

    private readonly TestResourceGroupAccess groupAccess = new();
    private ResourceGroup visible = null!;
    private ResourceGroup hidden = null!;

    protected override void ConfigureTestServices(IServiceCollection services) => groupAccess.ReplaceIn(services);

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        visible = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("visible"));
        hidden = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("hidden"));
    }

    [Fact]
    public async Task An_update_starts_to_use_only_a_connection_the_caller_can_read()
    {
        var service = await SeedServiceAsync();
        var readable = await ConnectAsync(service, visible);
        var concealed = await ConnectAsync(service, hidden);
        var missing = new Connection(ObjectId.GenerateNewId().ToString(), "missing");

        EditOnly(visible);
        Assert.Equal(Authorized, (await UpdateAsync(service, Host(readable))).Code);
        var denied = await UpdateAsync(service, Host(concealed));
        var absent = await UpdateAsync(service, Host(missing));

        Assert.Equal((HttpStatusCode.NotFound, ConnectionNotFound), (denied.Status, denied.Code));
        Assert.DoesNotContain(hidden.Id, denied.Body);
        // A hidden and a missing connection answer alike: the caller gets back only the name it sent.
        Assert.Equal((absent.Status, absent.Code), (denied.Status, denied.Code));
        Assert.Contains(concealed.Name, denied.Body);
        Assert.DoesNotContain(concealed.Id, denied.Body);

        // Reading the destination's group is enough; changing the service needs its own group only.
        groupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole> { [visible.Id] = TenantRole.Member, [hidden.Id] = TenantRole.Viewer });
        Assert.Equal(Authorized, (await UpdateAsync(service, Host(concealed))).Code);
    }

    /// <summary>
    ///     The read hides the name of such a connection, so the caller sends null for it. Any other null gets the same
    ///     answer, whether the service uses a hidden connection or none.
    /// </summary>
    [Fact]
    public async Task An_update_keeps_a_hidden_connection_without_its_name_and_adds_no_other_value_of_it()
    {
        var service = await SeedServiceAsync();
        var concealed = await ConnectAsync(service, hidden);
        await Fixture.Database
            .WebServices()
            .ReplaceOneAsync(item => item.Id == service.Id, service with { Spec = Spec(Stored(concealed)).ToDomain() });
        EditOnly(visible);
        var unnamed = new WebServiceConnectionValue(null, "Host");

        Assert.Equal(Authorized, (await UpdateAsync(service, unnamed)).Code);
        Assert.Equal(Authorized, (await UpdateAsync(service)).Code);

        foreach (var other in new[]
                 {
                     unnamed with { ValueKind = "Port" },
                     new WebServiceConnectionValue(null, "Configuration", "Database"),
                 })
        {
            var refused = await UpdateAsync(service, other);
            Assert.Equal((HttpStatusCode.BadRequest, NameRequired), (refused.Status, refused.Code));
            Assert.DoesNotContain(concealed.Id, refused.Body);
            Assert.DoesNotContain(concealed.Name, refused.Body);
        }

        // The second variable uses no connection at all, and the answer does not differ.
        var unused = await UpdateAsync(service, unnamed, unnamed);
        Assert.Equal((HttpStatusCode.BadRequest, NameRequired), (unused.Status, unused.Code));
        // Its name does not help either: naming it needs the right to read it.
        var named = await UpdateAsync(service, Host(concealed));
        Assert.Equal((HttpStatusCode.NotFound, ConnectionNotFound), (named.Status, named.Code));
    }

    /// <summary>The caller still sees that the variable is used, because their change must keep or remove it.</summary>
    [Fact]
    public async Task Every_read_names_only_the_connections_that_the_caller_can_read()
    {
        var service = await SeedServiceAsync();
        var readable = await ConnectAsync(service, visible);
        var concealed = await ConnectAsync(service, hidden);
        await Fixture.Database
            .WebServices()
            .ReplaceOneAsync(
                item => item.Id == service.Id,
                service with { Spec = Spec(Stored(readable), Stored(concealed)).ToDomain() });
        await SeedReleaseAsync(service, Stored(concealed));

        await AssertNamesAsync(readable.Name, concealed.Name, concealed.Name);
        EditOnly(visible);
        await AssertNamesAsync(readable.Name, null, null);

        async Task AssertNamesAsync(
            string? first,
            string? second,
            string? released)
        {
            var one = (await Client.GetFromJsonAsync<WebServiceDto>($"/api/v1/web-services/{service.Id}"))!;
            var listed = (await Client.GetFromJsonAsync<PaginatedResponse<WebServiceDto>>(
                "/api/v1/web-services?pageNumber=1&pageSize=10"))!;
            var history = (await Client.GetFromJsonAsync<WebServiceReleaseHistoryDto>(
                $"/api/v1/web-services/{service.Id}/releases"))!;
            foreach (var spec in new[] { one.Spec, Assert.Single(listed.Items).Spec })
            {
                Assert.Equal(first, spec.Config.ConnectionEnvironmentReferences["CONNECTION_0"].Connection);
                var other = spec.Config.ConnectionEnvironmentReferences["CONNECTION_1"];
                Assert.Equal((concealed.Id, second), (other.ConnectionId, other.Connection));
            }

            Assert.Equal(
                released,
                Assert.Single(history.Releases.Items)
                    .Spec
                    .Config
                    .ConnectionEnvironmentReferences["CONNECTION_0"].Connection);
        }
    }

    [Fact]
    public async Task A_rollback_restores_only_connections_the_caller_can_read()
    {
        var service = await SeedServiceAsync();
        var readable = await ConnectAsync(service, visible);
        var concealed = await ConnectAsync(service, hidden);
        var missing = new Connection(ObjectId.GenerateNewId().ToString(), "missing");
        EditOnly(visible);

        await SeedReleaseAsync(service, Stored(readable));
        Assert.Equal(Authorized, (await RollbackAsync(service)).Code);

        await SeedReleaseAsync(service, Stored(concealed));
        var denied = await RollbackAsync(service);
        await SeedReleaseAsync(service, Stored(missing));
        var absent = await RollbackAsync(service);

        Assert.Equal((HttpStatusCode.NotFound, ConnectionNotFound), (denied.Status, denied.Code));
        Assert.Equal((absent.Status, absent.Code), (denied.Status, denied.Code));
        // The release history already lists the connection, so the answer may name it, but never its group.
        Assert.Contains(concealed.Id, denied.Body);
        Assert.DoesNotContain(hidden.Id, denied.Body);

        await SeedReleaseAsync(service, Stored(concealed));
        groupAccess.Reset(Data.TenantId);
        Assert.Equal(Authorized, (await RollbackAsync(service)).Code);
    }

    private void EditOnly(ResourceGroup group) => groupAccess.Grant(
        Data.TenantId,
        new Dictionary<string, TenantRole> { [group.Id] = TenantRole.Member });

    private static WebServiceConnectionValue Host(Connection connection) => new(connection.Name, "Host");

    private static ConnectionEnvironmentReferenceDto Stored(Connection connection) => new(connection.Id, "Host");

    private static WebServiceSpecDto Spec(params ConnectionEnvironmentReferenceDto[] references)
    {
        var spec = TestData.ValidWebServiceSpec();
        return spec with
        {
            Config = spec.Config with
            {
                ConnectionEnvironmentReferences = references
                    .Select((reference, index) => (Name: $"CONNECTION_{index}", reference))
                    .ToImmutableDictionary(item => item.Name, item => item.reference),
            },
        };
    }

    private Task<WebService> SeedServiceAsync() => Fixture.DbContext.InsertWebServiceAsync(
        Data.SeedWebService(visible.Id, id: ObjectId.GenerateNewId().ToString(), activeRevision: OldRevision + 1));

    private async Task<Connection> ConnectAsync(WebService service, ResourceGroup destination)
    {
        var name = $"c-{ObjectId.GenerateNewId().ToString()[^10..]}";
        var stored = await Fixture.Database.InsertResourceConnectionAsync(
            Data.TenantId,
            name,
            service.Id,
            service.ResourceGroupId,
            ObjectId.GenerateNewId().ToString(),
            destination.Id);
        return new Connection(stored.Id, name);
    }

    private async Task SeedReleaseAsync(WebService service, ConnectionEnvironmentReferenceDto reference)
    {
        var releases = Fixture.Database.GetCollection<WebServiceRelease>("WebServiceReleases");
        await releases.DeleteManyAsync(item => item.WebServiceId == service.Id);
        var now = DateTime.UtcNow;
        await releases.InsertOneAsync(
            WebServiceReleaseFactory.CreatePending(
                service.TenantId,
                service.Id,
                OldRevision,
                WebServiceReleaseAction.Create,
                actorUserId: null,
                actorEmail: null,
                Spec(reference).ToDomain(),
                new WebServiceReleaseDeployment(
                    ObjectId.GenerateNewId().ToString(),
                    ObjectId.GenerateNewId().ToString(),
                    OldRevision,
                    1,
                    WebServiceReleaseDeploymentOutcome.Succeeded,
                    now,
                    null,
                    null),
                traceId: null,
                correlationId: null,
                new WebServiceReleaseFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), now),
                service.Exposure));
    }

    private async Task<Answer> UpdateAsync(WebService service, params WebServiceConnectionValue[] references)
    {
        var spec = Spec().ToCommand();
        spec = spec with
        {
            Config = spec.Config with
            {
                ConnectionEnvironmentReferences = references
                    .Select((reference, index) => (Name: $"CONNECTION_{index}", reference))
                    .ToImmutableDictionary(item => item.Name, item => item.reference),
            },
        };
        return await AnswerAsync(
            await Client.PutAsJsonAsync(
                $"/api/v1/web-services/{service.Name}",
                new UpdateWebServiceRequestBody(spec, [], WebServiceExposureMode.Private, Replicas: 2)));
    }

    private async Task<Answer> RollbackAsync(WebService service) => await AnswerAsync(
        await Client.PostAsJsonAsync(
            $"/api/v1/web-services/{service.Name}/rollback",
            new { targetRevision = OldRevision, expectedRevision = service.ActiveRevision }));

    private static async Task<Answer> AnswerAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            return new Answer(
                response.StatusCode,
                document.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null,
                body);
        }
    }

    private sealed record Connection(
        string Id,
        string Name
    );

    private sealed record Answer(
        HttpStatusCode Status,
        string? Code,
        string Body
    );
}
