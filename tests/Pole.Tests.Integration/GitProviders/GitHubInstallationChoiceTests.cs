// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Audit.Domain;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.GitHub;
using Pole.Features.GitProviders.Domain;
using Pole.Features.Tenants.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitProviders;

/// <summary>
///     The user authorizes the app first and chooses an installation afterwards. The server connects only what it
///     has checked itself, and spends the setup only together with a saved connection.
/// </summary>
[Collection(IntegrationTestCollection.Global3)]
public sealed class GitHubInstallationChoiceTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string Routes = "/api/v1/git-provider-connections/github";
    private const string NotFound = "git-providers.github.setup-not-found";
    private const string NotAvailable = "git-providers.github.installation-not-available";
    private const string Changed = "git-providers.github.installation-changed";

    [Fact]
    public async Task Authorization_comes_first_with_pkce_and_the_tokens_stay_out_of_the_database()
    {
        using var started = await PostAsync("authorize", null);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        using var body = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        var authorizeUrl = new Uri(body.RootElement.GetProperty("authorizeUrl").GetString()!);
        var query = QueryHelpers.ParseQuery(authorizeUrl.Query);
        Assert.Equal("/login/oauth/authorize", authorizeUrl.AbsolutePath);
        Assert.Equal("S256", query["code_challenge_method"].Single());

        using var callback = await AuthorizeAsync(State(authorizeUrl));

        var location = callback.Headers.Location!;
        var returned = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal("/integrations/connect", location.AbsolutePath);
        Assert.Equal("choose", returned["github"].Single());
        Assert.Equal(Data.TenantId, returned["tenant"].Single());
        var token = SetupToken(callback);
        Assert.DoesNotContain(token, location.Query, StringComparison.Ordinal);
        Assert.Equal(
            query["code_challenge"].Single(),
            new GitHubSetupTokenService().CreateCodeChallenge(GitHubClient.LastCodeVerifier!));
        var stored = (await StoredAttemptAsync()).ToJson();
        Assert.DoesNotContain(token, stored, StringComparison.Ordinal);
        Assert.DoesNotContain(GitHubClient.LastUserAccessToken!, stored, StringComparison.Ordinal);
        Assert.DoesNotContain(GitHubClient.LastCodeVerifier!, stored, StringComparison.Ordinal);
        Assert.Equal(0, await ConnectionCountAsync());
        Assert.Empty(
            await Fixture.Database.TenantAuditRecords().Find(FilterDefinition<TenantAuditRecord>.Empty).ToListAsync());

        using var replay = await AuthorizeAsync(State(authorizeUrl));
        AssertError(replay, "/integrations/connect", "expired-or-invalid-state");
    }

    [Fact]
    public async Task Every_installation_has_the_status_that_the_checks_gave_it()
    {
        GitHubClient.UserInstallations =
        [
            Installation("1", "available"),
            Installation("2", "partial"),
            Installation("3", "suspended") with { IsSuspended = true },
            Installation("4", "no-contents") with { Permissions = new Dictionary<string, string>() },
            Installation("5", "refused"),
            Installation("6", "slow"),
            Installation("7", "empty"),
            Installation("8", "unreadable"),
        ];
        GitHubClient.HasMoreUserInstallations = true;
        GitHubClient.InstallationRepositories["2"] = 3;
        GitHubClient.CheckFailures["5"] = new GitHubApiException("Refused.", HttpStatusCode.Forbidden);
        GitHubClient.CheckFailures["6"] = new TaskCanceledException();
        GitHubClient.UserRepositories["7"] = 0;
        GitHubClient.InstallationRepositories["7"] = 0;
        GitHubClient.CheckFailures["8"] = new JsonException();

        using var response = await PostAsync("installations", new { setupToken = await StartAsync() });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("hasMore").GetBoolean());
        Assert.Equal(
            [
                ("1", "Available", 1), ("2", "IncompleteAccess", null), ("3", "Suspended", null),
                ("4", "ContentsPermissionRequired", null), ("5", "CheckFailed", null), ("6", "CheckFailed", null),
                ("7", "IncompleteAccess", 0), ("8", "CheckFailed", null),
            ],
            body.RootElement
                .GetProperty("items")
                .EnumerateArray()
                .Select(item => (item.GetProperty("installationId").GetString()!,
                    item.GetProperty("status").GetString()!,
                    item.GetProperty("repositoryCount").ValueKind is JsonValueKind.Null
                        ? (int?)null
                        : item.GetProperty("repositoryCount").GetInt32())));
        var first = body.RootElement.GetProperty("items")[0];
        Assert.Equal("available", first.GetProperty("accountLogin").GetString());
        Assert.Equal("Organization", first.GetProperty("accountType").GetString());
        Assert.Equal("Selected", first.GetProperty("repositorySelection").GetString());
        Assert.Equal("https://github.com/settings/installations/1", first.GetProperty("gitHubUrl").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("connectedAs").ValueKind);
    }

    [Fact]
    public async Task First_installation_finds_an_empty_list()
    {
        GitHubClient.UserInstallations = [];

        using var response = await PostAsync("installations", new { setupToken = await StartAsync() });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Empty(body.RootElement.GetProperty("items").EnumerateArray());
        Assert.False(body.RootElement.GetProperty("hasMore").GetBoolean());
    }

    [Fact]
    public async Task Choice_connects_once_and_reading_the_list_does_not_spend_the_setup()
    {
        var token = await StartAsync();
        using var read = await PostAsync("installations", new { setupToken = token });
        using var readAgain = await PostAsync("installations", new { setupToken = token });
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(HttpStatusCode.OK, readAgain.StatusCode);

        using var connected = await ConnectAsync(token, "42", "github-test");

        Assert.Equal(HttpStatusCode.OK, connected.StatusCode);
        var connection = await Fixture.DbContext.GitProviderConnections.Find(_ => true).SingleAsync();
        using var body = JsonDocument.Parse(await connected.Content.ReadAsStringAsync());
        Assert.Equal(connection.Id, body.RootElement.GetProperty("connectionId").GetString());
        Assert.Equal(
            (Data.TenantId, "github-test", "42", "lsbV", Data.UserId),
            (connection.TenantId, connection.TechnicalName, connection.ExternalInstallationId, connection.AccountLogin,
                connection.CreatedByUserId));
        var record = Assert.Single(await Fixture.Database.AuditRecordsForAsync(Data.TenantId, connection.Id));
        Assert.Equal("pole/git-provider-connection.connected", record.ActionId);
        var state = (await StoredAttemptAsync())["State"].AsBsonDocument;
        Assert.False(state.Contains("ConfirmationTokenHash"));
        Assert.False(state.Contains("Installations"));

        using var repeated = await ConnectAsync(token, "42", "github-test");
        await AssertProblemAsync(repeated, HttpStatusCode.NotFound, NotFound);
        using var listed = await PostAsync("installations", new { setupToken = token });
        await AssertProblemAsync(listed, HttpStatusCode.NotFound, NotFound);
    }

    [Fact]
    public async Task Disconnected_installation_can_be_connected_again()
    {
        using var first = await ConnectAsync(await StartAsync(), "42", "github-test");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var connection = await Fixture.DbContext.GitProviderConnections.Find(_ => true).SingleAsync();
        using var disconnected = await Client.DeleteAsync($"/api/v1/git-provider-connections/{connection.Id}");
        Assert.Equal(HttpStatusCode.NoContent, disconnected.StatusCode);

        var otherTenant = await AddTenantAsync();
        using var second = await ConnectAsync(await StartAsync(otherTenant), "42", "other-name", otherTenant);

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var again = await Fixture.DbContext.GitProviderConnections.Find(_ => true).SingleAsync();
        Assert.Equal((otherTenant, "other-name"), (again.TenantId, again.TechnicalName));
    }

    [Fact]
    public async Task Only_available_installations_of_the_checked_list_can_be_chosen()
    {
        GitHubClient.UserInstallations =
        [
            Installation("1", "available"), Installation("2", "partial"),
            Installation("3", "suspended") with { IsSuspended = true },
        ];
        GitHubClient.InstallationRepositories["2"] = 3;
        var token = await StartAsync();
        // The app can read these installations now, but the user's access was not confirmed for them.
        GitHubClient.InstallationRepositories["2"] = 1;
        GitHubClient.UserInstallations = [Installation("3", "resumed"), Installation("99", "unlisted")];

        foreach (var installationId in new[] { "2", "3", "99" })
        {
            using var refused = await ConnectAsync(token, installationId, "github-test");
            await AssertProblemAsync(refused, HttpStatusCode.Conflict, NotAvailable);
        }

        Assert.Equal(0, await ConnectionCountAsync());
        using var available = await ConnectAsync(token, "1", "github-test");
        Assert.Equal(HttpStatusCode.OK, available.StatusCode);
    }

    [Theory]
    [InlineData("suspended", HttpStatusCode.Conflict, Changed)]
    [InlineData("permission", HttpStatusCode.Conflict, Changed)]
    [InlineData("repositories", HttpStatusCode.Conflict, Changed)]
    [InlineData("removed", HttpStatusCode.Conflict, Changed)]
    [InlineData("unavailable", HttpStatusCode.BadGateway, "git-providers.provider.unavailable")]
    public async Task Installation_that_changed_after_the_check_is_not_connected(
        string change,
        HttpStatusCode status,
        string code)
    {
        var token = await StartAsync();
        var installation = GitHubClient.Installation;
        switch (change)
        {
            case "suspended":
                GitHubClient.Installation = installation with { IsSuspended = true };
                break;
            case "permission":
                GitHubClient.Installation = installation with { Permissions = new Dictionary<string, string>() };
                break;
            case "repositories":
                GitHubClient.InstallationRepositories["42"] = 2;
                break;
            case "removed":
                GitHubClient.CheckFailures["42"] = new GitHubApiException("Missing.", HttpStatusCode.NotFound);
                break;
            case "unavailable":
                GitHubClient.CheckFailures["42"] = new GitHubApiException("GitHub could not be reached.");
                break;
        }

        using var refused = await ConnectAsync(token, "42", "github-test");

        await AssertProblemAsync(refused, status, code);
        Assert.Equal(0, await ConnectionCountAsync());
        GitHubClient.Installation = installation;
        GitHubClient.InstallationRepositories.Clear();
        GitHubClient.CheckFailures.Clear();
        using var restored = await ConnectAsync(token, "42", "github-test");
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
    }

    [Fact]
    public async Task Installation_of_another_tenant_looks_ordinary_and_is_refused_without_a_name()
    {
        await InsertConnectionAsync("507f1f77bcf86cd799439099", "42", "secret-name");
        GitHubClient.UserInstallations = [GitHubClient.Installation, Installation("43", "free")];
        var token = await StartAsync();
        using var list = await PostAsync("installations", new { setupToken = token });
        Assert.DoesNotContain("secret-name", await list.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var refused = await ConnectAsync(token, "42", "github-test");

        var problem = await AssertProblemAsync(
            refused,
            HttpStatusCode.Conflict,
            "git-providers.github.installation-already-linked");
        Assert.DoesNotContain("secret-name", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("507f1f77bcf86cd799439099", problem, StringComparison.Ordinal);
        using var another = await ConnectAsync(token, "43", "github-test");
        Assert.Equal(HttpStatusCode.OK, another.StatusCode);
    }

    [Fact]
    public async Task Connected_installation_shows_its_name_and_keeps_it()
    {
        await InsertConnectionAsync(Data.TenantId, "42", "existing", "old-login");
        var token = await StartAsync();
        using var list = await PostAsync("installations", new { setupToken = token });
        using var body = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal("existing", body.RootElement.GetProperty("items")[0].GetProperty("connectedAs").GetString());

        using var renamed = await ConnectAsync(token, "42", "another");
        await AssertProblemAsync(renamed, HttpStatusCode.Conflict, "git-providers.connections.name-mismatch");
        using var refreshed = await ConnectAsync(token, "42", "existing");

        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var connection = await Fixture.DbContext.GitProviderConnections.Find(_ => true).SingleAsync();
        Assert.Equal(("existing", "lsbV"), (connection.TechnicalName, connection.AccountLogin));
    }

    [Fact]
    public async Task Refused_name_does_not_spend_the_setup()
    {
        await InsertConnectionAsync(Data.TenantId, "7", "taken");
        var token = await StartAsync();

        using var invalid = await ConnectAsync(token, "42", "Not Valid");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var taken = await ConnectAsync(token, "42", "taken");
        await AssertProblemAsync(taken, HttpStatusCode.Conflict, "git-providers.connections.name-conflict");

        using var free = await ConnectAsync(token, "42", "free");
        Assert.Equal(HttpStatusCode.OK, free.StatusCode);
    }

    [Fact]
    public async Task Racing_setups_save_one_connection_and_the_loser_keeps_its_setup()
    {
        GitHubClient.UserInstallations = [Installation("1", "one"), Installation("2", "two")];
        var tokens = new[] { await StartAsync(), await StartAsync() };

        var responses = await Task.WhenAll(
            ConnectAsync(tokens[0], "1", "same-name"),
            ConnectAsync(tokens[1], "2", "same-name"));

        var loser = Array.FindIndex(responses, response => response.StatusCode is not HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, responses[1 - loser].StatusCode);
        await AssertProblemAsync(responses[loser], HttpStatusCode.Conflict, "git-providers.connections.name-conflict");
        Assert.Equal(1, await ConnectionCountAsync());
        using var retried = await ConnectAsync(tokens[loser], loser == 0 ? "1" : "2", "second-name");
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
    }

    [Fact]
    public async Task Two_tenants_racing_for_one_installation_leave_it_with_one_of_them()
    {
        GitHubClient.UserInstallations = [Installation("1", "contested"), Installation("2", "free")];
        var tenants = new[] { Data.TenantId, await AddTenantAsync() };
        var tokens = new[] { await StartAsync(tenants[0]), await StartAsync(tenants[1]) };

        var responses = await Task.WhenAll(
            ConnectAsync(tokens[0], "1", "first-name", tenants[0]),
            ConnectAsync(tokens[1], "1", "second-name", tenants[1]));

        var loser = Array.FindIndex(responses, response => response.StatusCode is not HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, responses[1 - loser].StatusCode);
        await AssertProblemAsync(
            responses[loser],
            HttpStatusCode.Conflict,
            "git-providers.github.installation-already-linked");
        var connection = await Fixture.DbContext.GitProviderConnections.Find(_ => true).SingleAsync();
        Assert.Equal(tenants[1 - loser], connection.TenantId);
        using var another = await ConnectAsync(tokens[loser], "2", "another-name", tenants[loser]);
        Assert.Equal(HttpStatusCode.OK, another.StatusCode);
    }

    [Fact]
    public async Task Token_used_twice_at_once_connects_once()
    {
        GitHubClient.UserInstallations = [Installation("1", "one"), Installation("2", "two")];
        var token = await StartAsync();

        var responses = await Task.WhenAll(ConnectAsync(token, "1", "first"), ConnectAsync(token, "2", "second"));

        Assert.Single(responses, response => response.StatusCode is HttpStatusCode.OK);
        await AssertProblemAsync(
            responses.Single(response => response.StatusCode is not HttpStatusCode.OK),
            HttpStatusCode.NotFound,
            NotFound);
        Assert.Equal(1, await ConnectionCountAsync());
    }

    [Fact]
    public async Task Somebody_who_opens_the_link_of_another_user_gives_nothing_to_either_of_them()
    {
        var follower = ObjectId.GenerateNewId().ToString();
        await UpdateMembersAsync(tenant => tenant.Members.Add(
            TenantFactory.CreateMember(tenant.Id, follower, "follower@example.test", TenantRole.Admin)));
        var otherTenant = await AddTenantAsync();
        // The callback goes to the browser of the follower, so only they have this token.
        var token = await StartAsync();

        using var list = await PostAsync("installations", new { setupToken = token }, user: follower);
        await AssertProblemAsync(list, HttpStatusCode.NotFound, NotFound);
        using var connect = await ConnectAsync(token, "42", "github-test", user: follower);
        await AssertProblemAsync(connect, HttpStatusCode.NotFound, NotFound);
        using var anotherTenant = await ConnectAsync(token, "42", "github-test", otherTenant);
        await AssertProblemAsync(anotherTenant, HttpStatusCode.NotFound, NotFound);
        // The user who started has no token. Nothing that they can know about the setup replaces it.
        var attempt = await StoredAttemptAsync();
        foreach (var known in new[]
                 {
                     attempt["State"]["ConfirmationTokenHash"].AsString[..43],
                     attempt["_id"].ToString()!.PadRight(43, '0'),
                 })
        {
            using var guessed = await PostAsync("installations", new { setupToken = known });
            await AssertProblemAsync(guessed, HttpStatusCode.NotFound, NotFound);
        }

        Assert.Equal(0, await ConnectionCountAsync());
        Assert.True((await StoredAttemptAsync())["State"].AsBsonDocument.Contains("Installations"));
    }

    [Fact]
    public async Task Setup_ends_with_its_time_and_needs_the_current_permission()
    {
        var token = await StartAsync();
        await SetRoleAsync(TenantRole.Member);
        using var forbiddenList = await PostAsync("installations", new { setupToken = token });
        using var forbidden = await ConnectAsync(token, "42", "github-test");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenList.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        await SetRoleAsync(TenantRole.Admin);
        await Fixture.DbContext.GitHubSetupAttempts.UpdateOneAsync(
            _ => true,
            Builders<GitHubSetupAttempt>.Update.Set(attempt => attempt.ExpiresAtUtc, DateTime.UtcNow.AddMinutes(-1)));
        using var expiredList = await PostAsync("installations", new { setupToken = token });
        await AssertProblemAsync(expiredList, HttpStatusCode.NotFound, NotFound);
        using var expired = await ConnectAsync(token, "42", "github-test");
        await AssertProblemAsync(expired, HttpStatusCode.NotFound, NotFound);
        Assert.Equal(0, await ConnectionCountAsync());
    }

    [Theory]
    [InlineData("42", "42")]
    // Anyone can change the address of the callback, so an ID that is not in the checked list goes nowhere.
    [InlineData("99", null)]
    public async Task New_installation_leads_to_the_same_list_and_is_only_selected_there(
        string returnedId,
        string? selectedId)
    {
        GitHubClient.UserInstallations = [Installation("41", "other"), GitHubClient.Installation];
        var installState = await InstallAsync();

        using var installed = await ReturnFromInstallationAsync(installState, returnedId);

        Assert.Equal("/login/oauth/authorize", installed.Headers.Location!.AbsolutePath);
        Assert.Equal("S256", QueryHelpers.ParseQuery(installed.Headers.Location.Query)["code_challenge_method"]);
        using var repeated = await ReturnFromInstallationAsync(installState, returnedId);
        AssertError(repeated, "/integrations/connect", "expired-or-invalid-state");
        using var callback = await AuthorizeAsync(State(installed.Headers.Location));
        var fragment = QueryHelpers.ParseQuery(callback.Headers.Location!.Fragment.TrimStart('#'));
        Assert.Equal(selectedId, fragment.TryGetValue("installation", out var selected) ? selected.Single() : null);
        var token = SetupToken(callback);
        using var unlisted = await ConnectAsync(token, "99", "github-test");
        await AssertProblemAsync(unlisted, HttpStatusCode.Conflict, NotAvailable);
        using var connected = await ConnectAsync(token, "41", "github-test");
        Assert.Equal(HttpStatusCode.OK, connected.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("42&x=1")]
    [InlineData("-1")]
    public async Task Return_without_a_usable_installation_ID_is_an_error_and_does_not_spend_the_setup(
        string returnedId)
    {
        var state = await InstallAsync();

        using var refused = await ReturnFromInstallationAsync(state, returnedId);

        AssertError(refused, "/integrations/connect", "invalid-installation-callback");
        using var accepted = await ReturnFromInstallationAsync(state, "42");
        Assert.Equal("/login/oauth/authorize", accepted.Headers.Location!.AbsolutePath);
    }

    [Fact]
    public async Task Failure_to_read_the_list_ends_the_setup_with_an_error()
    {
        GitHubClient.UserInstallationsFailure = new GitHubApiException("Refused.", HttpStatusCode.Forbidden);
        using var started = await PostAsync("authorize", null);
        using var body = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        var state = State(new Uri(body.RootElement.GetProperty("authorizeUrl").GetString()!));

        using var failed = await AuthorizeAsync(state);

        AssertError(failed, "/integrations/connect", "oauth-verification-failed");
        using var replay = await AuthorizeAsync(state);
        AssertError(replay, "/integrations/connect", "expired-or-invalid-state");
    }

    [Theory]
    [InlineData("installations")]
    [InlineData("connect")]
    public async Task Malformed_token_is_rejected(string route)
    {
        using var response = await PostAsync(
            route,
            new { setupToken = "not-a-token", installationId = "42", technicalName = "github-test" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>Starts a setup, follows the GitHub callback without a Pole session and returns the setup token.</summary>
    private async Task<string> StartAsync(string? tenantId = null)
    {
        using var started = await PostAsync("authorize", null, tenantId);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        using var body = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        using var callback = await AuthorizeAsync(
            State(new Uri(body.RootElement.GetProperty("authorizeUrl").GetString()!)));
        return SetupToken(callback);
    }

    /// <summary>Starts a setup on the installation page of GitHub and returns its state.</summary>
    private async Task<string> InstallAsync()
    {
        using var started = await PostAsync("install", null);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        using var body = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        return State(new Uri(body.RootElement.GetProperty("installUrl").GetString()!));
    }

    private Task<HttpResponseMessage> ReturnFromInstallationAsync(string state, string installationId) =>
        GetWithoutSessionAsync(
            $"/api/v1/integrations/github/setup-complete?installation_id={Uri.EscapeDataString(installationId)}" +
            $"&setup_action=install&state={Uri.EscapeDataString(state)}");

    private Task<HttpResponseMessage> AuthorizeAsync(string state) => GetWithoutSessionAsync(
        "/api/v1/integrations/github/oauth-callback?code=test-code&state=" + Uri.EscapeDataString(state));

    private async Task<HttpResponseMessage> GetWithoutSessionAsync(string uri)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add("X-Test-Unauthenticated", "true");
        return await Client.SendAsync(request);
    }

    private Task<HttpResponseMessage> ConnectAsync(
        string setupToken,
        string installationId,
        string technicalName,
        string? tenantId = null,
        string? user = null) => PostAsync("connect", new { setupToken, installationId, technicalName }, tenantId, user);

    private async Task<HttpResponseMessage> PostAsync(
        string route,
        object? body,
        string? tenantId = null,
        string? user = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Routes}/{route}");
        request.Headers.Add(TenantHeaders.TenantId, tenantId ?? Data.TenantId);
        request.Headers.Add(TestAuthenticationHandler.UserHeader, user ?? Data.UserId);
        if (body is not null)
            request.Content = System.Net.Http.Json.JsonContent.Create(body);
        return await Client.SendAsync(request);
    }

    private static GitHubInstallation Installation(string id, string login) => new(
        id,
        $"account-{id}",
        login,
        "Organization",
        "selected",
        new Dictionary<string, string> { ["contents"] = "read" },
        false,
        $"https://github.com/settings/installations/{id}");

    private static async Task<string> AssertProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(status, response.StatusCode);
        using var problem = JsonDocument.Parse(body);
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
        return body;
    }

    private static void AssertError(
        HttpResponseMessage response,
        string path,
        string reason)
    {
        var location = response.Headers.Location!;
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal(path, location.AbsolutePath);
        Assert.Equal(("error", reason), (query["github"].Single(), query["reason"].Single()));
        Assert.Empty(location.Fragment);
    }

    private static string State(Uri uri) => QueryHelpers.ParseQuery(uri.Query)["state"].Single()!;

    private static string SetupToken(HttpResponseMessage callback) => Fragment(callback, "github-setup");

    private static string Fragment(HttpResponseMessage callback, string key) =>
        QueryHelpers.ParseQuery(callback.Headers.Location!.Fragment.TrimStart('#'))[key].Single()!;

    private Task<BsonDocument> StoredAttemptAsync() => Fixture.Database
        .GetCollection<BsonDocument>("GitHubSetupAttempts")
        .Find(FilterDefinition<BsonDocument>.Empty)
        .SingleAsync();

    private Task<long> ConnectionCountAsync() =>
        Fixture.DbContext.GitProviderConnections.CountDocumentsAsync(FilterDefinition<GitProviderConnection>.Empty);

    private Task InsertConnectionAsync(
        string tenantId,
        string installationId,
        string technicalName,
        string accountLogin = "lsbV") => Fixture.DbContext.GitProviderConnections.InsertOneAsync(
        GitProviderConnectionFactory.Create(
            tenantId,
            technicalName,
            GitProviderKind.GitHub,
            installationId,
            "1001",
            accountLogin,
            GitProviderAccountType.User,
            GitProviderRepositorySelection.Selected,
            Data.UserId,
            GitProviderConnectionFactory.DefaultOptions));

    private async Task<string> AddTenantAsync()
    {
        var tenant = TenantFactory.Create("Other", ObjectId.GenerateNewId().ToString());
        await Fixture.DbContext.Tenants.InsertOneAsync(
            tenant with
            {
                Members = [TenantFactory.CreateMember(tenant.Id, Data.UserId, Data.UserEmail, TenantRole.Owner)],
            });
        return tenant.Id;
    }

    private Task SetRoleAsync(TenantRole role) => UpdateMembersAsync(tenant =>
        [.. tenant.Members.Select(member => member with { Role = role })]);

    private async Task UpdateMembersAsync(
        Func<Tenant, System.Collections.Immutable.ImmutableList<TenantMember>> members)
    {
        var tenant = await Fixture.DbContext.Tenants.Find(item => item.Id == Data.TenantId).SingleAsync();
        await Fixture.DbContext.Tenants.ReplaceOneAsync(
            item => item.Id == tenant.Id,
            tenant with { Members = members(tenant) });
    }
}
