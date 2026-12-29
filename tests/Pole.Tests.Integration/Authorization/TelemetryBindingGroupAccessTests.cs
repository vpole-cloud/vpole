// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Telemetry.Application;
using Pole.Features.Telemetry.Domain;
using Pole.Tests.Integration.Infrastructure;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>A WebService of one group that sends telemetry to a destination of another group.</summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class TelemetryBindingGroupAccessTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string Bindings = "/api/v1/telemetry/bindings";
    private const string Defaults = "/api/v1/telemetry/group-defaults";
    private const string WebServiceType = "pole/web-service";
    private readonly TestResourceGroupAccess access = new();
    private string serviceGroup = "";
    private string destinationGroup = "";
    private string service = "";
    private TelemetryDestination destination = null!;

    protected override void ConfigureTestServices(IServiceCollection services) => access.ReplaceIn(services);

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        serviceGroup = (await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("services"))).Id;
        destinationGroup = (await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("platform"))).Id;
        service = (await Fixture.DbContext.InsertWebServiceAsync(Data.SeedWebService(serviceGroup))).Id;
        await Fixture.Database
            .GetCollection<ResourceRegistration>("ResourceRegistrations")
            .InsertOneAsync(
                ResourceRegistrationFactory.Create(
                    Data.TenantId,
                    serviceGroup,
                    ResourceTypeId.Create(WebServiceType),
                    service,
                    "web-api",
                    null,
                    new ResourceRegistrationFactory.CreateOptions(
                        ObjectId.GenerateNewId().ToString(),
                        DateTime.UtcNow)));
        destination = await Fixture.DbContext.InsertTelemetryDestinationAsync(
            Data.TenantId,
            destinationGroup,
            "shared-traces");
    }

    [Fact]
    public async Task Sending_to_another_group_needs_use_there_and_write_on_the_resource()
    {
        Grant(TenantRole.Member, TenantRole.Viewer);
        await AssertForbiddenAsync(() => BindAsync(), TelemetryPermissions.DestinationsUse);
        await AssertForbiddenAsync(() => SetDefaultAsync(), TelemetryPermissions.DestinationsUse);
        Grant(TenantRole.Viewer, TenantRole.Member);
        await AssertForbiddenAsync(() => BindAsync(), TelemetryPermissions.BindingsWrite);
        await AssertForbiddenAsync(() => SetDefaultAsync(), TelemetryPermissions.BindingsWrite);
        Assert.Equal(0, await CountAsync("TelemetryBindings"));
        Assert.Equal(0, await CountAsync("TelemetryGroupDefaults"));

        Grant(TenantRole.Member, TenantRole.Member);
        using var bound = await BindAsync();
        Assert.Equal(HttpStatusCode.OK, bound.StatusCode);
        using var defaulted = await SetDefaultAsync();
        Assert.Equal(HttpStatusCode.OK, defaulted.StatusCode);
    }

    [Fact]
    public async Task A_reader_who_cannot_see_the_destination_group_learns_only_that_it_is_elsewhere()
    {
        Grant(TenantRole.Member, TenantRole.Member);
        (await BindAsync()).Dispose();
        (await SetDefaultAsync()).Dispose();
        await Fixture.Database
            .GetCollection<TelemetryDestinationDelivery>("TelemetryDestinationDeliveries")
            .InsertOneAsync(
                TelemetryDestinationDelivery.Create(destination.Id, Data.TenantId)
                    .Stop(TelemetryDeliveryReason.SecretNotReadable, DateTime.UtcNow));
        Assert.Contains("SecretNotReadable", await Client.GetStringAsync(Query()));

        access.Select(Data.TenantId, serviceGroup);
        var hidden = await Client.GetStringAsync(Query());
        Assert.Contains("\"state\":\"Failing\"", hidden);
        Assert.DoesNotContain("SecretNotReadable", hidden);
        foreach (var route in new[] { Query(), $"{Defaults}/{serviceGroup}" })
        {
            var json = await Client.GetStringAsync(route);
            Assert.Contains("\"visible\":false", json);
            Assert.Contains("\"state\":\"Failing\"", json);
            Assert.DoesNotContain("SecretNotReadable", json);
            Assert.DoesNotContain(destination.Id, json);
            Assert.DoesNotContain(destination.Name, json);
        }

        using var bind = await BindAsync();
        Assert.Equal(HttpStatusCode.NotFound, bind.StatusCode);
        Assert.Contains("telemetry.destination-not-found", await bind.Content.ReadAsStringAsync());
        var activity = await Client.GetStringAsync(
            $"/api/v1/audit-records/resource?resourceType={Uri.EscapeDataString(WebServiceType)}&resourceId={service}");
        Assert.Contains("pole/telemetry-binding.set", activity);
        Assert.DoesNotContain(destination.Name, activity);
        Assert.DoesNotContain(destination.Id, activity);

        // Refusing the destination does not name it, so it needs no access to its group.
        using var optOut = await Client.PutAsJsonAsync(
            Bindings,
            new
            {
                resourceType = WebServiceType,
                resourceId = service,
                delivery = new { kind = "OptedOut" },
            });
        Assert.Equal(HttpStatusCode.OK, optOut.StatusCode);
        using var removed = await Client.DeleteAsync(Query());
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
    }

    [Fact]
    public async Task A_reader_who_cannot_see_the_users_of_a_destination_learns_only_that_there_are_some()
    {
        const string nobody = "\"groupDefaults\":0,\"firstGroupIds\":[],\"resources\":0";
        var one = $"/api/v1/telemetry/destinations/{destination.Id}";
        var users = $"{one}/users";
        await AssertHiddenAsync(false);

        Grant(TenantRole.Member, TenantRole.Member);
        (await BindAsync()).Dispose();
        Assert.Contains("\"name\":\"web-api\"", await Client.GetStringAsync(users));
        await AssertHiddenAsync(true);

        Grant(TenantRole.Member, TenantRole.Member);
        (await Client.DeleteAsync(Query())).Dispose();
        await AssertHiddenAsync(false);
        Grant(TenantRole.Member, TenantRole.Member);
        (await SetDefaultAsync()).Dispose();
        Assert.Contains(serviceGroup, await Client.GetStringAsync(users));
        Assert.Contains(
            $"\"groupDefaults\":1,\"firstGroupIds\":[\"{serviceGroup}\"]",
            await Client.GetStringAsync(one));
        await AssertHiddenAsync(true);

        async Task AssertHiddenAsync(bool used)
        {
            access.Select(Data.TenantId, destinationGroup);
            foreach (var route in new[] { users, one, "/api/v1/telemetry/destinations" })
            {
                var json = await Client.GetStringAsync(route);
                Assert.Contains($"\"hiddenUsers\":{(used ? "true" : "false")}", json);
                Assert.Contains(route == users ? "\"items\":[],\"totalCount\":0" : nobody, json);
                Assert.DoesNotContain(serviceGroup, json);
                Assert.DoesNotContain(service, json);
                Assert.DoesNotContain("web-api", json);
            }
        }
    }

    [Fact]
    public async Task A_caller_without_the_resource_group_finds_neither_resource_nor_default()
    {
        access.Select(Data.TenantId, destinationGroup);
        using var services = await Client.GetAsync($"{Defaults}/{serviceGroup}/services");
        Assert.Equal(HttpStatusCode.NotFound, services.StatusCode);
        using var read = await Client.GetAsync(Query());
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Contains("web-services.not-found", await read.Content.ReadAsStringAsync());
        using var bind = await BindAsync();
        Assert.Equal(HttpStatusCode.NotFound, bind.StatusCode);
        using var readDefault = await Client.GetAsync($"{Defaults}/{serviceGroup}");
        Assert.Equal(HttpStatusCode.NotFound, readDefault.StatusCode);
        Assert.Contains("telemetry.resource-group-not-found", await readDefault.Content.ReadAsStringAsync());
        Assert.Null(readDefault.Headers.ETag);

        // Who may read the choices of the group learns the version of "no default yet".
        access.Select(Data.TenantId, serviceGroup);
        using var visible = await Client.GetAsync($"{Defaults}/{serviceGroup}");
        Assert.Equal(HttpStatusCode.NotFound, visible.StatusCode);
        Assert.Equal($"\"{serviceGroup}.0\"", visible.Headers.ETag?.Tag);
        access.Select(Data.TenantId, destinationGroup);
        using var setDefault = await SetDefaultAsync();
        Assert.Equal(HttpStatusCode.NotFound, setDefault.StatusCode);
    }

    [Fact]
    public async Task The_default_of_a_deleting_group_can_be_read_and_removed_but_not_set()
    {
        (await SetDefaultAsync()).Dispose();
        var group = await Fixture.DbContext.ResourceGroups.Find(item => item.Id == serviceGroup).SingleAsync();
        await Fixture.DbContext.ResourceGroups.ReplaceOneAsync(
            item => item.Id == serviceGroup,
            group.RequestDeletion(group.UpdatedAtUtc.AddMinutes(1)));
        var destinationRoute
            = $"/api/v1/telemetry/destinations/{destination.Id}?expectedRevision={destination.Revision}";

        using var read = await Client.GetAsync($"{Defaults}/{serviceGroup}");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var set = await SetDefaultAsync();
        Assert.Equal(HttpStatusCode.Conflict, set.StatusCode);
        Assert.Contains("telemetry.group-unavailable", await set.Content.ReadAsStringAsync());
        using var used = await Client.DeleteAsync(destinationRoute);
        Assert.Equal(HttpStatusCode.Conflict, used.StatusCode);
        Assert.Contains("telemetry.destination-in-use", await used.Content.ReadAsStringAsync());

        using var removed = await Client.DeleteAsync($"{Defaults}/{serviceGroup}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        var activity = await Client.GetFromJsonAsync<JsonElement>(
            $"/api/v1/audit-records/resource?resourceType=pole%2Fresource-group&resourceId={serviceGroup}");
        var latest = activity.GetProperty("items")[0];
        Assert.Contains("pole/telemetry-group-default.removed", latest.GetRawText());
        Assert.Contains($"\"name\":\"{group.Name}\"", latest.GetRawText());
    }

    private void Grant(TenantRole inServiceGroup, TenantRole inDestinationGroup) => access.Grant(
        Data.TenantId,
        new Dictionary<string, TenantRole>
        {
            [serviceGroup] = inServiceGroup,
            [destinationGroup] = inDestinationGroup,
        });

    private string Query() => $"{Bindings}?resourceType={Uri.EscapeDataString(WebServiceType)}&resourceId={service}";

    private Task<HttpResponseMessage> BindAsync() => Client.PutAsJsonAsync(
        Bindings,
        new
        {
            resourceType = WebServiceType,
            resourceId = service,
            delivery = new
            {
                kind = "Destination",
                destinationId = destination.Id,
                signals = new { logs = true, metrics = true, traces = true },
            },
        });

    private Task<HttpResponseMessage> SetDefaultAsync() => Client.PutAsJsonAsync(
        $"{Defaults}/{serviceGroup}",
        new
        {
            delivery = new
            {
                destinationId = destination.Id,
                signals = new { logs = true, metrics = true, traces = true },
            },
        });

    private static async Task AssertForbiddenAsync(Func<Task<HttpResponseMessage>> send, string permission)
    {
        using var response = await send();
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {body}");
        Assert.Contains(permission, body);
    }

    private Task<long> CountAsync(string collection) => Fixture.Database
        .GetCollection<BsonDocument>(collection)
        .CountDocumentsAsync(new BsonDocument("TenantId", ObjectId.Parse(Data.TenantId)));
}
