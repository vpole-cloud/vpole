// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Application.Endpoints;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Secrets;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed class SecretAuditApiTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string Route = "/api/v1/secrets";

    [Fact]
    public async Task Accepted_changes_are_recorded_without_values_and_refused_changes_are_not()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("secret-audit"));
        var service = Data.CreateWebServiceRequest(group.Id).Body;
        using var consumerResponse = await Client.PostAsJsonAsync("/api/v1/web-services/", service);
        await AssertStatusAsync(HttpStatusCode.Accepted, consumerResponse);
        var consumer = (await consumerResponse.Content.ReadFromJsonAsync<CreateWebServiceResponse>())!.WebServiceId;
        using var createdResponse = await Client.PostAsJsonAsync(
            Route,
            new
            {
                resourceGroupId = group.Id,
                isolationScopeId = group.DefaultIsolationScopeId,
                name = "audited",
                purpose = "tests",
                values = new { password = "first-value" },
            });
        await AssertStatusAsync(HttpStatusCode.Created, createdResponse);
        var secret = (await createdResponse.Content.ReadFromJsonAsync<SecretMetadata>())!.Id;

        using var stale = await Client.SupplySecretValuesAsync("audited", "\"a.1\"", [("password", "stale-value")]);
        await AssertStatusAsync(HttpStatusCode.PreconditionFailed, stale);
        using var supplied = await Client.SupplySecretValuesAsync(secret, ("password", "second-value"), ("user", "u"));
        await AssertStatusAsync(HttpStatusCode.OK, supplied);
        var binding = new
        {
            consumerType = "pole/web-service",
            consumerId = consumer,
            allDeployments = true,
            deploymentIds = Array.Empty<string>(),
            keyMappings = new Dictionary<string, string> { ["password"] = "APP_PASSWORD" },
        };
        foreach (var expected in new[] { HttpStatusCode.OK, HttpStatusCode.Conflict })
            using (var bound = await Client.PostAsJsonAsync($"{Route}/{secret}/bindings", binding))
                await AssertStatusAsync(expected, bound);
        var usage = (await Client.GetFromJsonAsync<SecretUsage[]>($"{Route}/{secret}/usage"))!;
        await DeleteAsync("audited", HttpStatusCode.Conflict);
        // A binding without a chosen name has its ID as its name.
        var bindingRoute = $"audited/bindings/{Assert.Single(usage).Binding.Id}";
        await DeleteAsync(bindingRoute, HttpStatusCode.NoContent);
        await DeleteAsync(bindingRoute, HttpStatusCode.NotFound);
        await DeleteAsync("audited", HttpStatusCode.NoContent);

        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, secret);
        Assert.Equal(
            [
                "pole/secret.created",
                "pole/secret.rotated",
                "pole/secret.bound",
                "pole/secret.detached",
                "pole/secret.deleted",
            ],
            records.Select(record => record.ActionId));
        Assert.All(
            records,
            record => Assert.Equal(new UserAuditActorRecord(Data.UserId, Data.UserEmail), record.Actor));
        Assert.All(
            records,
            record => Assert.Equal(
                new AuditSubjectRecord("pole/secret", secret, "audited", group.Id, null),
                record.Subjects[0]));
        Assert.Equal([new AuditChangeRecord("version", new AuditChangeValuesRecord(null, "1"))], records[0].Changes);
        Assert.Equal(
            [
                new AuditChangeRecord("version", new AuditChangeValuesRecord("1", "2")),
                new AuditChangeRecord("keyNames", null),
            ],
            records[1].Changes);
        var consumerSubject = new AuditSubjectRecord("pole/web-service", consumer, service.Name, group.Id, null);
        Assert.Equal(consumerSubject, records[2].Subjects[1]);
        Assert.Equal(consumerSubject, records[3].Subjects[1]);
        Assert.Empty(records[2].Changes);
        Assert.Equal(
            [records[2].Id, records[3].Id],
            (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, consumer))
            .Where(record => record.ActionId.StartsWith("pole/secret.", StringComparison.Ordinal))
            .Select(record => record.Id));

        // Values, mappings and key names never reach a stored document.
        var stored = (await Fixture.Database
                .GetCollection<BsonDocument>("TenantAuditRecords")
                .Find(new BsonDocument("TenantId", Data.TenantId))
                .ToListAsync()).Select(document => document.ToJson())
            .ToList();
        Assert.NotEmpty(stored);
        foreach (var text in new[] { "first-value", "stale-value", "second-value", "APP_PASSWORD", "password" })
            Assert.All(stored, json => Assert.DoesNotContain(text, json, StringComparison.Ordinal));
    }

    private async Task DeleteAsync(string route, HttpStatusCode expected)
    {
        using var response = await Client.DeleteAsync($"{Route}/{route}");
        await AssertStatusAsync(expected, response);
    }

    private static async Task AssertStatusAsync(HttpStatusCode expected, HttpResponseMessage response) => Assert.True(
        response.StatusCode == expected,
        $"{response.RequestMessage?.RequestUri}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
}
