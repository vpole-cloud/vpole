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
        var missing = ObjectId.GenerateNewId().ToString();

        EditOnly(visible);
        Assert.Equal(Authorized, (await UpdateAsync(service, Host(readable))).Code);
        var denied = await UpdateAsync(service, Host(concealed));
        var absent = await UpdateAsync(service, Host(missing));

        Assert.Equal((HttpStatusCode.NotFound, ConnectionNotFound), (denied.Status, denied.Code));
        Assert.DoesNotContain(hidden.Id, denied.Body);
        // A hidden and a missing connection answer alike: the caller gets back only the ID it sent.
        Assert.Equal((absent.Status, absent.Code), (denied.Status, denied.Code));
        Assert.Contains(concealed, denied.Body);

        // Reading the destination's group is enough; changing the service needs its own group only.
        groupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole> { [visible.Id] = TenantRole.Member, [hidden.Id] = TenantRole.Viewer });
        Assert.Equal(Authorized, (await UpdateAsync(service, Host(concealed))).Code);
    }

    [Fact]
    public async Task An_update_keeps_the_values_already_in_use_but_adds_none_from_a_hidden_connection()
    {
        var service = await SeedServiceAsync();
        var concealed = await ConnectAsync(service, hidden);
        var current = Host(concealed);
        await Fixture.Database.WebServices().ReplaceOneAsync(
            item => item.Id == service.Id,
            service with { Spec = Spec(current).ToDomain() });
        EditOnly(visible);

        Assert.Equal(Authorized, (await UpdateAsync(service, current)).Code);
        Assert.Equal(Authorized, (await UpdateAsync(service)).Code);

        var port = await UpdateAsync(service, current, current with { ValueKind = "Port" });
        Assert.Equal((HttpStatusCode.NotFound, ConnectionNotFound), (port.Status, port.Code));
        var key = await UpdateAsync(service, new ConnectionEnvironmentReferenceDto(concealed, "Configuration", "Database"));
        Assert.Equal((HttpStatusCode.NotFound, ConnectionNotFound), (key.Status, key.Code));
    }

    [Fact]
    public async Task A_rollback_restores_only_connections_the_caller_can_read()
    {
        var service = await SeedServiceAsync();
        var readable = await ConnectAsync(service, visible);
        var concealed = await ConnectAsync(service, hidden);
        var missing = ObjectId.GenerateNewId().ToString();
        EditOnly(visible);

        await SeedReleaseAsync(service, Host(readable));
        Assert.Equal(Authorized, (await RollbackAsync(service)).Code);

        await SeedReleaseAsync(service, Host(concealed));
        var denied = await RollbackAsync(service);
        await SeedReleaseAsync(service, Host(missing));
        var absent = await RollbackAsync(service);

        Assert.Equal((HttpStatusCode.NotFound, ConnectionNotFound), (denied.Status, denied.Code));
        Assert.Equal((absent.Status, absent.Code), (denied.Status, denied.Code));
        // The release history already lists the connection, so the answer may name it, but never its group.
        Assert.Contains(concealed, denied.Body);
        Assert.DoesNotContain(hidden.Id, denied.Body);

        await SeedReleaseAsync(service, Host(concealed));
        groupAccess.Reset(Data.TenantId);
        Assert.Equal(Authorized, (await RollbackAsync(service)).Code);
    }

    private void EditOnly(ResourceGroup group) => groupAccess.Grant(
        Data.TenantId,
        new Dictionary<string, TenantRole> { [group.Id] = TenantRole.Member });

    private static ConnectionEnvironmentReferenceDto Host(string connectionId) => new(connectionId, "Host", null);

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
        Data.SeedWebService(
            visible.Id,
            id: ObjectId.GenerateNewId().ToString(),
            activeRevision: OldRevision + 1));

    private async Task<string> ConnectAsync(WebService service, ResourceGroup destination) =>
        (await Fixture.Database.InsertResourceConnectionAsync(
            Data.TenantId,
            $"c-{ObjectId.GenerateNewId().ToString()[^10..]}",
            service.Id,
            service.ResourceGroupId,
            ObjectId.GenerateNewId().ToString(),
            destination.Id)).Id;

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
                [
                    new WebServiceReleaseDeployment(
                        ObjectId.GenerateNewId().ToString(),
                        ObjectId.GenerateNewId().ToString(),
                        OldRevision,
                        1,
                        WebServiceReleaseDeploymentOperation.Apply,
                        WebServiceReleaseDeploymentOutcome.Succeeded,
                        now,
                        null,
                        null),
                ],
                traceId: null,
                correlationId: null,
                new WebServiceReleaseFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), now),
                service.Exposure));
    }

    private async Task<Answer> UpdateAsync(WebService service, params ConnectionEnvironmentReferenceDto[] references) =>
        await AnswerAsync(
            await Client.PutAsJsonAsync(
                $"/api/v1/web-services/{service.Id}",
                new UpdateWebServiceRequestBody(Spec(references), [], WebServiceExposureMode.Private, Replicas: 2)));

    private async Task<Answer> RollbackAsync(WebService service) => await AnswerAsync(
        await Client.PostAsJsonAsync(
            $"/api/v1/web-services/{service.Id}/rollback",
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

    private sealed record Answer(
        HttpStatusCode Status,
        string? Code,
        string Body
    );
}
