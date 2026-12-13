// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Application;
using Pole.Features.Audit.Domain;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Platform.Hosting;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;
using JsonContent = System.Net.Http.Json.JsonContent;

namespace Pole.Tests.Integration.Audit;

[Collection(IntegrationTestCollection.Global)]
public sealed class AuditRequestContextTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string Ingress = "10.42.0.7";
    private const string UserAgent = "AuditContextTest/1.0";
    private static readonly JsonSerializerOptions Json = PoleHttpJson.CreateSerializerOptions();

    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.Configure<TrustedProxySettings>(settings => settings.TrustedProxies = [Ingress]);

    [Fact]
    public async Task User_and_token_changes_record_the_client_behind_the_trusted_proxy()
    {
        Client.DefaultRequestHeaders.Add(TestApiApplication.TestRemoteAddressHeader, Ingress);
        Client.DefaultRequestHeaders.Add(TestAuthenticationHandler.SessionHeader, "session-1");
        Client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        var serviceId = await CreateWebServiceAsync(forwardedFor: "203.0.113.9");

        using var tokenResponse = await Client.PostAsJsonAsync(
            $"/api/v1/web-services/{serviceId}/deployment-tokens",
            new { name = "ci-pipeline" });
        using var tokenJson = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync());
        using (var byToken = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/web-services/{serviceId}/image-tag"))
        {
            byToken.Content = JsonContent.Create(new { tag = "1.28", source = "ci" }, options: Json);
            byToken.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                tokenJson.RootElement.GetProperty("rawToken").GetString());
            byToken.Headers.Add("X-Forwarded-For", "198.51.100.20");
            using var tokenUpdate = await Client.SendAsync(byToken);
            Assert.Equal(HttpStatusCode.Accepted, tokenUpdate.StatusCode);
        }

        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, serviceId);
        var created = records.Single(record => record.ActionId == "pole/web-service.created");
        var byTokenRecord = records.Single(record => record.Actor is CredentialAuditActorRecord);
        Assert.Equal(
            new AuditRequestContextRecord("203.0.113.9", UserAgent, "session-1", null),
            created.RequestContext);
        Assert.Equal(
            new AuditRequestContextRecord("198.51.100.20", UserAgent, null, null),
            byTokenRecord.RequestContext);
    }

    [Fact]
    public async Task A_sender_that_is_not_a_trusted_proxy_is_recorded_as_the_client()
    {
        Client.DefaultRequestHeaders.Add(TestApiApplication.TestRemoteAddressHeader, "198.51.100.4");

        var serviceId = await CreateWebServiceAsync(forwardedFor: "192.0.2.1");

        var record = Assert.Single(await Fixture.Database.AuditRecordsForAsync(Data.TenantId, serviceId));
        Assert.Equal("198.51.100.4", record.RequestContext!.ClientAddress);
        Assert.Null(record.RequestContext.SessionId);
    }

    [Fact]
    public async Task A_platform_operation_records_the_request_in_both_logs()
    {
        Client.DefaultRequestHeaders.Add(TestApiApplication.TestRemoteAddressHeader, "203.0.113.30");
        Client.DefaultRequestHeaders.Add(TestAuthenticationHandler.SessionHeader, "admin-session");
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        using var response = await Client.PutAsJsonAsync(
            $"/api/v1/platform/tenants/{Data.TenantId}/quota",
            new { limits = new[] { new { key = "WebServiceCount", value = 2 } } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var expected = new AuditRequestContextRecord("203.0.113.30", null, "admin-session", null);
        var platform = Assert.Single(
            await Fixture.Database.PlatformAuditRecordsForAsync("pole/tenant-quota.updated", Data.TenantId));
        var tenant = Assert.Single(await Fixture.Database.AuditRecordsForAsync(Data.TenantId, Data.TenantId));
        Assert.Equal(expected, platform.RequestContext);
        Assert.Equal(expected, tenant.RequestContext);
    }

    private async Task<string> CreateWebServiceAsync(string forwardedFor)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("context"));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/web-services");
        request.Content = JsonContent.Create(Data.CreateWebServiceRequest(group.Id, "context").Body, options: Json);
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        using var response = await Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CreateWebServiceResponse>())!.WebServiceId;
    }
}

[Collection(IntegrationTestCollection.Global2)]
public sealed class AuditRequestContextDisabledTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.Configure<AuditSettings>(settings => settings.RecordRequestContext = false);

    [Fact]
    public async Task With_recording_off_records_have_no_request_context()
    {
        Client.DefaultRequestHeaders.Add(TestApiApplication.TestRemoteAddressHeader, "203.0.113.9");
        Client.DefaultRequestHeaders.Add(TestAuthenticationHandler.SessionHeader, "session-1");
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("off"));

        using var response = await Client.PostAsJsonAsync(
            "/api/v1/web-services",
            Data.CreateWebServiceRequest(group.Id, "off").Body);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var serviceId = (await response.Content.ReadFromJsonAsync<CreateWebServiceResponse>())!.WebServiceId;
        var record = Assert.Single(await Fixture.Database.AuditRecordsForAsync(Data.TenantId, serviceId));
        Assert.Null(record.RequestContext);
    }
}
