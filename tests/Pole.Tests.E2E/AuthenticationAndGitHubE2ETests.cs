// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Pole.Testing;
using Pole.Tests.E2E.Infrastructure;
using Xunit;

namespace Pole.Tests.E2E;

[Collection(PoleE2ECollection.Name)]
public sealed class AuthenticationAndGitHubE2ETests(
    PoleE2EFixture fixture
)
{
    private readonly TestTimings _timings = new(typeof(AuthenticationAndGitHubE2ETests));

    [Fact]
    public async Task Tenant_authorization_blocks_foreign_GitHub_installation_before_the_provider_is_called()
    {
        using var caseTiming = _timings.Measure("e2e.case");
        using var testEvidence = new TestPhaseJournal(
            nameof(Tenant_authorization_blocks_foreign_GitHub_installation_before_the_provider_is_called)).Activate();
        using var reset = await fixture.Stub.PostAsync("/__e2e/reset", content: null);
        reset.EnsureSuccessStatusCode();

        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Post,
            "/api/v1/git-provider-connections/github/install",
            fixture.Alpha,
            fixture.Beta.DefaultTenantId);
        request.Content = JsonContent.Create(new { TechnicalName = "github-e2e" });
        using var response = await fixture.Api.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var journal = await fixture.Stub.GetFromJsonAsync<JsonElement[]>("/__e2e/requests");
        Assert.NotNull(journal);
        Assert.Empty(journal);
    }

    [Fact]
    public async Task GitHub_installation_and_OAuth_callback_are_completed_against_the_local_stub()
    {
        using var caseTiming = _timings.Measure("e2e.case");
        using var testEvidence
            = new TestPhaseJournal(nameof(GitHub_installation_and_OAuth_callback_are_completed_against_the_local_stub))
                .Activate();
        using var reset = await fixture.Stub.PostAsync("/__e2e/reset", content: null);
        reset.EnsureSuccessStatusCode();

        using var begin = fixture.CreateAuthenticatedRequest(
            HttpMethod.Post,
            "/api/v1/git-provider-connections/github/install",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        begin.Content = JsonContent.Create(new { TechnicalName = "github-e2e" });
        using var beginResponse = await fixture.Api.SendAsync(begin);
        beginResponse.EnsureSuccessStatusCode();
        using var beginJson = JsonDocument.Parse(await beginResponse.Content.ReadAsStreamAsync());
        var installationUrl = beginJson.RootElement.GetProperty("installUrl").GetString();
        Assert.False(string.IsNullOrWhiteSpace(installationUrl));

        using var callbackResponse = await fixture.Stub.GetAsync(installationUrl!);
        callbackResponse.EnsureSuccessStatusCode();
        await fixture.ConfirmGitHubConnectionAsync(callbackResponse, fixture.Alpha);

        using var connectionsRequest = fixture.CreateAuthenticatedRequest(
            HttpMethod.Get,
            "/api/v1/git-provider-connections",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        using var connectionsResponse = await fixture.Api.SendAsync(connectionsRequest);
        connectionsResponse.EnsureSuccessStatusCode();
        using var connections = JsonDocument.Parse(await connectionsResponse.Content.ReadAsStreamAsync());
        Assert.Contains(
            connections.RootElement.EnumerateArray(),
            connection => string.Equals(
                connection.GetProperty("accountLogin").GetString(),
                "pole-e2e",
                StringComparison.Ordinal));

        var journal = await fixture.Stub.GetFromJsonAsync<JsonElement[]>("/__e2e/requests");
        Assert.NotNull(journal);
        Assert.Contains(journal, request => request.GetProperty("path").GetString() == "/app/installations/42");
        Assert.Contains(journal, request => request.GetProperty("path").GetString() == "/login/oauth/access_token");
    }

    [Fact]
    public async Task Installed_app_is_connected_disconnected_and_connected_again_by_choosing_it()
    {
        using var caseTiming = _timings.Measure("e2e.case");
        using var testEvidence
            = new TestPhaseJournal(nameof(Installed_app_is_connected_disconnected_and_connected_again_by_choosing_it))
                .Activate();
        using (var installed = await fixture.Stub.PutAsJsonAsync(
                   "/__e2e/installations",
                   new { ids = new[] { 42, 43, 44, 45 } }))
            installed.EnsureSuccessStatusCode();
        try
        {
            // GitHub shows the settings of an installed app and never calls back, so this setup cannot finish.
            using var begun = await PostAsync("github/install", new { TechnicalName = "never-finished" });
            using var installationPage
                = await fixture.Stub.GetAsync(begun.RootElement.GetProperty("installUrl").GetString());
            Assert.Equal(HttpStatusCode.OK, installationPage.StatusCode);
            Assert.Equal("/apps/pole-e2e/installations/new", installationPage.RequestMessage!.RequestUri!.AbsolutePath);

            for (var round = 0; round < 2; round++)
            {
                var setupToken = await AuthorizeAsync();
                using var list = await PostAsync("github/installations", new { SetupToken = setupToken });
                Assert.Equal(
                    ["42:Available", "43:IncompleteAccess", "44:Suspended", "45:Available"],
                    list.RootElement
                        .GetProperty("items")
                        .EnumerateArray()
                        .Select(item => $"{item.GetProperty("installationId")}:{item.GetProperty("status")}"));

                using var connected = await PostAsync(
                    "github/connect",
                    new { SetupToken = setupToken, InstallationId = "45", TechnicalName = "chosen-github" });
                using var disconnect = fixture.CreateAuthenticatedRequest(
                    HttpMethod.Delete,
                    $"/api/v1/git-provider-connections/{connected.RootElement.GetProperty("connectionId")}",
                    fixture.Alpha,
                    fixture.Alpha.DefaultTenantId);
                using var disconnected = await fixture.Api.SendAsync(disconnect);
                Assert.Equal(HttpStatusCode.NoContent, disconnected.StatusCode);
            }
        }
        finally
        {
            using var reset = await fixture.Stub.PostAsync("/__e2e/reset", content: null);
        }
    }

    private async Task<string> AuthorizeAsync()
    {
        using var started = await PostAsync("github/authorize", body: null);
        using var callback = await fixture.Stub.GetAsync(started.RootElement.GetProperty("authorizeUrl").GetString());
        callback.EnsureSuccessStatusCode();
        var returned = callback.RequestMessage!.RequestUri!;
        Assert.Equal("/integrations/connect", returned.AbsolutePath);
        return QueryHelpers.ParseQuery(returned.Fragment.TrimStart('#'))["github-setup"].Single()!;
    }

    private async Task<JsonDocument> PostAsync(string route, object? body)
    {
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Post,
            $"/api/v1/git-provider-connections/{route}",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await fixture.Api.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
}
