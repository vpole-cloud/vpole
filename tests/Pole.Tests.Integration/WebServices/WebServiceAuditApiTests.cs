// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;
using JsonContent = System.Net.Http.Json.JsonContent;

namespace Pole.Tests.Integration.WebServices;

[Collection(IntegrationTestCollection.Global4)]
public sealed class WebServiceAuditApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string MarkerName = "AUDIT_MARKER_NAME_7f3a";
    private const string MarkerValue = "audit-marker-value-7f3a";
    private const string ChangedMarkerValue = "audit-marker-value-changed-91c2";

    [Fact]
    public async Task Api_mutations_record_the_signed_in_user_or_token_without_secret_values()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("audit"));
        var body = Data.CreateWebServiceRequest(group.Id, "audited").Body;
        var config = body.Spec.Config with
        {
            EnvironmentVariables = body.Spec.Config.EnvironmentVariables.SetItem(MarkerName, MarkerValue),
        };
        body = body with { Spec = body.Spec with { Config = config } };
        using var create = await Client.PostAsJsonAsync("/api/v1/web-services", body);
        Assert.Equal(HttpStatusCode.Accepted, create.StatusCode);
        var serviceId = (await create.Content.ReadFromJsonAsync<CreateWebServiceResponse>())!.WebServiceId;

        var changedSpec = body.Spec with
        {
            Config = config with
            {
                EnvironmentVariables = config.EnvironmentVariables.SetItem(MarkerName, ChangedMarkerValue)
            },
        };
        using var update = await Client.PutAsJsonAsync(
            $"/api/v1/web-services/{serviceId}",
            new UpdateWebServiceRequestBody(
                changedSpec,
                ImmutableHashSet.Create("audited"),
                body.Exposure,
                Replicas: 2,
                ExpectedRevision: 1));
        Assert.Equal(HttpStatusCode.Accepted, update.StatusCode);

        using var tokenResponse = await Client.PostAsJsonAsync(
            $"/api/v1/web-services/{serviceId}/deployment-tokens",
            new { name = "ci-pipeline" });
        Assert.Equal(HttpStatusCode.Created, tokenResponse.StatusCode);
        using var tokenJson = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync());
        var rawToken = tokenJson.RootElement.GetProperty("rawToken").GetString()!;
        var tokenId = tokenJson.RootElement.GetProperty("token").GetProperty("id").GetString()!;

        using (var byToken = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/web-services/{serviceId}/image-tag"))
        {
            byToken.Content = JsonContent.Create(new { tag = "1.28", source = "ci" });
            byToken.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawToken);
            using var tokenUpdate = await Client.SendAsync(byToken);
            Assert.Equal(HttpStatusCode.Accepted, tokenUpdate.StatusCode);
        }

        using var userUpdate = await Client.PatchAsJsonAsync(
            $"/api/v1/web-services/{serviceId}/image-tag",
            new { tag = "1.29", source = "manual" });
        Assert.Equal(HttpStatusCode.Accepted, userUpdate.StatusCode);
        using var redeploy = await Client.PostAsync(
            $"/api/v1/web-services/{serviceId}/redeploy?expectedRevision=4",
            null);
        Assert.Equal(HttpStatusCode.Accepted, redeploy.StatusCode);

        using var revoke = await Client.DeleteAsync($"/api/v1/web-services/{serviceId}/deployment-tokens/{tokenId}");
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        var revokedAt
            = (await Fixture.Database.WebServiceDeploymentTokens().Find(item => item.Id == tokenId).SingleAsync())
            .RevokedAtUtc;
        using var repeated = await Client.DeleteAsync($"/api/v1/web-services/{serviceId}/deployment-tokens/{tokenId}");
        Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);
        Assert.Equal(
            revokedAt,
            (await Fixture.Database.WebServiceDeploymentTokens().Find(item => item.Id == tokenId).SingleAsync())
            .RevokedAtUtc);

        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, serviceId);
        Assert.Equal(
            [
                "pole/web-service.created",
                "pole/web-service.updated",
                "pole/web-service.deployment-token-created",
                "pole/web-service.image-tag-changed",
                "pole/web-service.image-tag-changed",
                "pole/web-service.redeployed",
                "pole/web-service.deployment-token-revoked",
            ],
            records.Select(record => record.ActionId));
        var user = new UserAuditActorRecord(Data.UserId, Data.UserEmail);
        var token = new CredentialAuditActorRecord("pole/web-service-deployment-token", tokenId, "ci-pipeline");
        Assert.Equal([user, user, user, token, user, user, user], records.Select(record => record.Actor));
        Assert.All(records, record => Assert.Equal(serviceId, record.Subjects[0].Id));

        Assert.Contains(
            new AuditChangeRecord("image.tag", new AuditChangeValuesRecord(null, "1.27")),
            records[0].Changes);
        Assert.Contains(new AuditChangeRecord("replicas", new AuditChangeValuesRecord(null, "2")), records[0].Changes);
        Assert.Equal(
            [new AuditChangeRecord("environmentVariables", null), new AuditChangeRecord("tags", null)],
            records[1].Changes);
        Assert.Equal(
            [new AuditChangeRecord("tokenName", new AuditChangeValuesRecord(null, "ci-pipeline"))],
            records[2].Changes);
        Assert.Equal(
            [new AuditChangeRecord("image.tag", new AuditChangeValuesRecord("1.27", "1.28"))],
            records[3].Changes);
        Assert.Equal(
            new AuditSubjectRecord("pole/web-service-deployment-token", tokenId, "ci-pipeline", null, null),
            records[6].Subjects[1]);

        var stored = string.Join(
            '\n',
            (await Fixture.Database
                .GetCollection<BsonDocument>("TenantAuditRecords")
                .Find(document => true)
                .ToListAsync()).Select(document => document.ToJson()));
        Assert.DoesNotContain(MarkerName, stored, StringComparison.Ordinal);
        Assert.DoesNotContain(MarkerValue, stored, StringComparison.Ordinal);
        Assert.DoesNotContain(ChangedMarkerValue, stored, StringComparison.Ordinal);
        Assert.DoesNotContain(rawToken, stored, StringComparison.Ordinal);

        // The changes of the service repeat the records and reveal no more than they do.
        var changesBody = await Client.GetStringAsync($"/api/v1/web-services/{serviceId}/changes");
        foreach (var hiddenText in new[] { MarkerName, MarkerValue, ChangedMarkerValue, rawToken, "deploymentTarget" })
            Assert.DoesNotContain(hiddenText, changesBody, StringComparison.OrdinalIgnoreCase);
        using var changes = JsonDocument.Parse(changesBody);
        var rows = changes.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(
            ["Redeploy", "ImageTagUpdate", "ImageTagUpdate", "Update", "Create"],
            rows.Select(row => row.GetProperty("action").GetString()));
        Assert.Equal(
            [null, "image.tag", "image.tag", "environmentVariables,tags"],
            rows[..4]
                .Select(row => string.Join(
                    ',',
                    row.GetProperty("release")
                        .GetProperty("changes")
                        .EnumerateArray()
                        .Select(change => change.GetProperty("field").GetString())))
                .Select(fields => fields.Length == 0 ? null : fields));
        Assert.Equal(
            "1.28",
            rows[2].GetProperty("release").GetProperty("changes")[0]
                .GetProperty("values")
                .GetProperty("after")
                .GetString());
        Assert.Equal("Credential", rows[2].GetProperty("actor").GetProperty("kind").GetString());
        Assert.Equal("ci-pipeline", rows[2].GetProperty("actor").GetProperty("name").GetString());
        Assert.Equal("User", rows[1].GetProperty("actor").GetProperty("kind").GetString());
        Assert.Equal(
            [true, false, false, false, false],
            rows.Select(row => row.GetProperty("release").GetProperty("isCurrent").GetBoolean()));

        foreach (var row in rows)
        {
            var details = await Client.GetStringAsync(
                $"/api/v1/web-services/{serviceId}/changes/{row.GetProperty("id").GetString()}");
            foreach (var hiddenText in new[] { MarkerName, MarkerValue, ChangedMarkerValue, rawToken })
                Assert.DoesNotContain(hiddenText, details, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Rejected_mutations_and_unknown_tokens_record_nothing()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("audit"));
        using var create = await Client.PostAsJsonAsync(
            "/api/v1/web-services",
            Data.CreateWebServiceRequest(group.Id, "rejected").Body);
        var serviceId = (await create.Content.ReadFromJsonAsync<CreateWebServiceResponse>())!.WebServiceId;
        var before = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, serviceId);

        using var stale = await Client.PostAsync($"/api/v1/web-services/{serviceId}/redeploy?expectedRevision=7", null);
        using var missingToken = await Client.DeleteAsync(
            $"/api/v1/web-services/{serviceId}/deployment-tokens/{ObjectId.GenerateNewId()}");

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missingToken.StatusCode);
        Assert.Equal(
            before.Select(record => record.Id),
            (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, serviceId)).Select(record => record.Id));
    }
}
