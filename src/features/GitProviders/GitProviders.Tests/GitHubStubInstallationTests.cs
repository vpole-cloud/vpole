// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.GitHub;
using Pole.Tests.E2E.GitHubStub;
using Xunit;

namespace Pole.Features.GitProviders.Tests;

/// <summary>Reads the installations of the stub with the real client, so both keep the same protocol.</summary>
public sealed class GitHubStubInstallationTests : IAsyncLifetime
{
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly WebApplication _stub = CreateStub();
    private GitHubAppClient _client = null!;

    public async Task InitializeAsync()
    {
        await _stub.StartAsync();
        var address = _stub.Urls.Single();
        _http.BaseAddress = new Uri(address);
        _client = new GitHubAppClient(
            _http,
            new GitHubAppOptions { ApiBaseUrl = address, WebBaseUrl = address },
            () => "app-jwt",
            new MemoryCache(new MemoryCacheOptions()),
            TimeProvider.System);
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _stub.DisposeAsync();
    }

    [Fact]
    public async Task NoInstallationExistsUntilAScenarioAddsOne()
    {
        var installations = await _client.GetUserInstallationsAsync(InstallationStubEndpoints.UserToken, 1, 100);

        Assert.Empty(installations.Items);
        Assert.False(installations.HasMore);
    }

    [Fact]
    public async Task InstallationsComeInPagesWithTheirState()
    {
        await InstallAsync(42, 43, 44);

        var first = await _client.GetUserInstallationsAsync(InstallationStubEndpoints.UserToken, 1, 2);
        var second = await _client.GetUserInstallationsAsync(InstallationStubEndpoints.UserToken, 2, 2);

        Assert.True(first.HasMore);
        Assert.False(second.HasMore);
        Assert.Equal(["42", "43"], first.Items.Select(installation => installation.Id));
        Assert.All(first.Items, installation => Assert.False(installation.IsSuspended));
        Assert.All(first.Items, installation => Assert.NotNull(installation.WebUrl));
        var suspended = Assert.Single(second.Items);
        Assert.Equal("44", suspended.Id);
        Assert.True(suspended.IsSuspended);
        Assert.True((await _client.GetInstallationAsync("44")).IsSuspended);
    }

    [Theory]
    [InlineData("42", 2, 2)]
    [InlineData("43", 1, 3)]
    public async Task RepositoriesOfTheUserAndOfTheInstallationAreCounted(
        string installationId,
        int readable,
        int installed)
    {
        Assert.Equal(
            readable,
            await _client.CountUserRepositoriesAsync(InstallationStubEndpoints.UserToken, installationId));
        Assert.Equal(installed, await _client.CountInstallationRepositoriesAsync(installationId));
    }

    [Fact]
    public async Task CountingAsTheAppThrowsARefusal()
    {
        var refused = await Assert.ThrowsAsync<GitHubApiException>(() =>
            _client.CountInstallationRepositoriesAsync("44"));

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Fact]
    public async Task AnotherTokenThanTheOneOfTheUserReadsNothing()
    {
        await InstallAsync(42);

        var list = await Assert.ThrowsAsync<GitHubApiException>(() =>
            _client.GetUserInstallationsAsync("app-jwt", 1, 100));
        var count = await Assert.ThrowsAsync<GitHubApiException>(() =>
            _client.CountUserRepositoriesAsync("app-jwt", "42"));

        Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, count.StatusCode);
    }

    [Fact]
    public async Task InstallationPageCallsBackOnlyWhenTheAppIsNotInstalled()
    {
        using var missing = await _http.GetAsync("/apps/pole-e2e/installations/new?state=opaque");
        var installations = await _client.GetUserInstallationsAsync(InstallationStubEndpoints.UserToken, 1, 100);
        using var installed = await _http.GetAsync("/apps/pole-e2e/installations/new?state=opaque");

        Assert.Equal(HttpStatusCode.Redirect, missing.StatusCode);
        Assert.Equal(
            "http://pole.test/api/v1/integrations/github/setup-complete" +
            "?installation_id=42&setup_action=install&state=opaque",
            missing.Headers.Location?.ToString());
        Assert.Equal("42", Assert.Single(installations.Items).Id);
        Assert.Equal(HttpStatusCode.OK, installed.StatusCode);
    }

    private async Task InstallAsync(params long[] ids)
    {
        using var response = await _http.PutAsJsonAsync("/__e2e/installations", new InstalledAppsRequest(ids));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static WebApplication CreateStub()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(
            [new KeyValuePair<string, string?>("GitHubStub:CallbackBaseUrl", "http://pole.test")]);
        builder.Services.AddSingleton<GitHubStubState>();
        var app = builder.Build();
        app.MapInstallationStub((_, _) => true);
        return app;
    }
}
