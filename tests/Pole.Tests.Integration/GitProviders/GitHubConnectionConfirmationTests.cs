// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitProviders.Domain;
using Pole.Features.Tenants.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitProviders;

/// <summary>
///     The GitHub steps run in whichever browser follows the links, so they only prepare a connection. The
///     user who started the setup confirms it with their own session.
/// </summary>
[Collection(IntegrationTestCollection.Global3)]
public sealed class GitHubConnectionConfirmationTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string Install = "/api/v1/git-provider-connections/github/install";
    private const string Complete = "/api/v1/git-provider-connections/github/complete";

    [Fact]
    public async Task GitHub_steps_alone_do_not_create_a_connection()
    {
        using var finished = await FinishGitHubStepsAsync();

        Assert.Equal(HttpStatusCode.Redirect, finished.StatusCode);
        Assert.Equal(0, await ConnectionCountAsync());
        Assert.Empty(
            await Fixture.Database.TenantAuditRecords().Find(FilterDefinition<TenantAuditRecord>.Empty).ToListAsync());
    }

    [Fact]
    public async Task Initiator_confirms_once_and_the_token_reaches_the_console_only_in_the_fragment()
    {
        using var finished = await FinishGitHubStepsAsync();
        var location = finished.Headers.Location!;
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal("/integrations", location.AbsolutePath);
        Assert.Equal("confirm", query["github"].Single());
        Assert.Equal(Data.TenantId, query["tenant"].Single());
        var token = ConfirmationToken(location);
        Assert.DoesNotContain(token, location.Query, StringComparison.Ordinal);
        var attempt = await Fixture.Database
            .GetCollection<BsonDocument>("GitHubSetupAttempts")
            .Find(FilterDefinition<BsonDocument>.Empty)
            .SingleAsync();
        Assert.DoesNotContain(token, attempt.ToJson(), StringComparison.Ordinal);

        using var confirmed = await ConfirmAsync(token, Data.UserId, Data.TenantId);

        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var connection = await Fixture.DbContext.GitProviderConnections.Find(_ => true).SingleAsync();
        using var body = JsonDocument.Parse(await confirmed.Content.ReadAsStringAsync());
        Assert.Equal(connection.Id, body.RootElement.GetProperty("connectionId").GetString());
        Assert.Equal(Data.TenantId, connection.TenantId);
        Assert.Equal(Data.UserId, connection.CreatedByUserId);

        using var repeated = await ConfirmAsync(token, Data.UserId, Data.TenantId);
        await AssertSetupNotFoundAsync(repeated);
        Assert.Equal(1, await ConnectionCountAsync());
    }

    [Fact]
    public async Task Another_administrator_or_another_tenant_cannot_confirm_and_does_not_spend_the_setup()
    {
        var otherAdministrator = ObjectId.GenerateNewId().ToString();
        await UpdateMembersAsync(tenant => tenant.Members.Add(
            TenantFactory.CreateMember(tenant.Id, otherAdministrator, "other@example.test", TenantRole.Admin)));
        var otherTenant = TenantFactory.Create("Other", ObjectId.GenerateNewId().ToString());
        await Fixture.DbContext.Tenants.InsertOneAsync(
            otherTenant with
            {
                Members =
                [
                    TenantFactory.CreateMember(otherTenant.Id, Data.UserId, Data.UserEmail, TenantRole.Owner),
                ],
            });
        using var finished = await FinishGitHubStepsAsync();
        var token = ConfirmationToken(finished.Headers.Location!);

        using var anotherUser = await ConfirmAsync(token, otherAdministrator, Data.TenantId);
        await AssertSetupNotFoundAsync(anotherUser);
        using var anotherTenant = await ConfirmAsync(token, Data.UserId, otherTenant.Id);
        await AssertSetupNotFoundAsync(anotherTenant);
        Assert.Equal(0, await ConnectionCountAsync());

        using var initiator = await ConfirmAsync(token, Data.UserId, Data.TenantId);
        Assert.Equal(HttpStatusCode.OK, initiator.StatusCode);
    }

    [Fact]
    public async Task Initiator_who_lost_the_permission_or_waited_too_long_cannot_confirm()
    {
        using var finished = await FinishGitHubStepsAsync();
        var token = ConfirmationToken(finished.Headers.Location!);

        await UpdateMembersAsync(tenant =>
            [.. tenant.Members.Select(member => member with { Role = TenantRole.Member })]);
        using var forbidden = await ConfirmAsync(token, Data.UserId, Data.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        await UpdateMembersAsync(tenant =>
            [.. tenant.Members.Select(member => member with { Role = TenantRole.Admin })]);
        await Fixture.DbContext.GitHubSetupAttempts.UpdateOneAsync(
            _ => true,
            Builders<GitHubSetupAttempt>.Update.Set(attempt => attempt.ExpiresAtUtc, DateTime.UtcNow.AddMinutes(-1)));
        using var expired = await ConfirmAsync(token, Data.UserId, Data.TenantId);
        await AssertSetupNotFoundAsync(expired);
        Assert.Equal(0, await ConnectionCountAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-token")]
    public async Task Malformed_token_is_rejected(string token)
    {
        using var response = await ConfirmAsync(token, Data.UserId, Data.TenantId);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>Starts the setup as the initiator, then follows the GitHub callbacks without a Pole session.</summary>
    private async Task<HttpResponseMessage> FinishGitHubStepsAsync()
    {
        using var begin = await Client.PostAsJsonAsync(Install, new { TechnicalName = "github-test" });
        Assert.Equal(HttpStatusCode.OK, begin.StatusCode);
        using var body = JsonDocument.Parse(await begin.Content.ReadAsStringAsync());
        var installUrl = new Uri(body.RootElement.GetProperty("installUrl").GetString()!);
        using var setup = await GetWithoutSessionAsync(
            "/api/v1/integrations/github/setup-complete?installation_id=42&setup_action=install&state=" +
            Uri.EscapeDataString(State(installUrl)));
        Assert.Equal(HttpStatusCode.Redirect, setup.StatusCode);
        return await GetWithoutSessionAsync(
            "/api/v1/integrations/github/oauth-callback?code=test-code&state=" +
            Uri.EscapeDataString(State(setup.Headers.Location!)));
    }

    private async Task<HttpResponseMessage> GetWithoutSessionAsync(string uri)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add("X-Test-Unauthenticated", "true");
        return await Client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> ConfirmAsync(
        string token,
        string userId,
        string tenantId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Complete);
        request.Headers.Add(TenantHeaders.TenantId, tenantId);
        request.Headers.Add(TestAuthenticationHandler.UserHeader, userId);
        request.Content = System.Net.Http.Json.JsonContent.Create(new { confirmationToken = token });
        return await Client.SendAsync(request);
    }

    private static async Task AssertSetupNotFoundAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("git-providers.github.setup-not-found", problem.RootElement.GetProperty("code").GetString());
    }

    private static string State(Uri uri) => QueryHelpers.ParseQuery(uri.Query)["state"].Single()!;

    private static string ConfirmationToken(Uri location) =>
        QueryHelpers.ParseQuery(location.Fragment.TrimStart('#'))["github-confirmation"].Single()!;

    private Task<long> ConnectionCountAsync() =>
        Fixture.DbContext.GitProviderConnections.CountDocumentsAsync(FilterDefinition<GitProviderConnection>.Empty);

    private async Task UpdateMembersAsync(Func<Tenant, ImmutableList<TenantMember>> members)
    {
        var tenant = await Fixture.DbContext.Tenants.Find(item => item.Id == Data.TenantId).SingleAsync();
        await Fixture.DbContext.Tenants.ReplaceOneAsync(
            item => item.Id == tenant.Id,
            tenant with { Members = members(tenant) });
    }
}
