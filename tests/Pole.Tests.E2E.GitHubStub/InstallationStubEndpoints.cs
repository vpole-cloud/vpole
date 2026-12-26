// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;

namespace Pole.Tests.E2E.GitHubStub;

/// <summary>An installation of the app, with the numbers of repositories that the app and the user can read.</summary>
public sealed record StubInstallation(
    long Id,
    string Login,
    int Repositories,
    int UserRepositories,
    bool Suspended
);

public sealed record InstalledAppsRequest(
    IReadOnlyList<long> Ids
);

/// <summary>
///     The installations of the app. A scenario says which of them exist before it starts; none do after a reset.
///     Following the installation link does not add one, so scenarios that repeat it keep getting a callback.
/// </summary>
public static class InstallationStubEndpoints
{
    public const string UserToken = "e2e-user-token";
    private const long DefaultInstallation = 42;
    private const string InstallationToken = "e2e-installation-token";

    private static readonly IReadOnlyDictionary<long, StubInstallation> Known = new[]
    {
        new StubInstallation(DefaultInstallation, "pole-e2e", Repositories: 2, UserRepositories: 2, Suspended: false),
        new StubInstallation(43, "pole-e2e-partial", Repositories: 3, UserRepositories: 1, Suspended: false),
        new StubInstallation(44, "pole-e2e-suspended", Repositories: 1, UserRepositories: 1, Suspended: true),
        // For scenarios that connect and disconnect: the others share the connection of the default installation.
        new StubInstallation(45, "pole-e2e-second", Repositories: 1, UserRepositories: 1, Suspended: false),
    }.ToDictionary(installation => installation.Id);

    public static void MapInstallationStub(
        this WebApplication app,
        Func<HttpRequest, IConfiguration, bool> isAuthorized)
    {
        app.MapPut(
            "/__e2e/installations",
            (
                HttpRequest request, InstalledAppsRequest body,
                GitHubStubState state, IConfiguration configuration) =>
            {
                if (!isAuthorized(request, configuration))
                    return Results.Unauthorized();
                if (!body.Ids.All(Known.ContainsKey))
                    return Results.BadRequest(new { error = "Unknown installation." });

                state.InstalledIds = body.Ids.Distinct().ToArray();
                return Results.NoContent();
            });

        app.MapGet(
            "/apps/{slug}/installations/new",
            (
                string slug, HttpRequest request,
                IConfiguration configuration, GitHubStubState state) =>
            {
                state.Record(request);
                // GitHub shows the settings of an installed app and calls back only after a change there.
                if (state.InstalledIds.Contains(DefaultInstallation))
                    return Results.Content("<h1>Configure the installed app</h1>", "text/html");

                state.InstalledIds = [.. state.InstalledIds, DefaultInstallation];
                var callbackBaseUrl = configuration["GitHubStub:CallbackBaseUrl"] ??
                    throw new InvalidOperationException("GitHubStub:CallbackBaseUrl is required.");
                var callbackUrl = QueryHelpers.AddQueryString(
                    $"{callbackBaseUrl.TrimEnd('/')}/api/v1/integrations/github/setup-complete",
                    new Dictionary<string, string?>
                    {
                        ["installation_id"] = DefaultInstallation.ToString(CultureInfo.InvariantCulture),
                        ["setup_action"] = "install",
                        ["state"] = request.Query["state"],
                    });
                return Results.Redirect(callbackUrl);
            });

        app.MapGet(
            "/user/installations",
            (
                HttpRequest request, GitHubStubState state,
                int page = 1, int per_page = 30) =>
            {
                state.Record(request);
                return !IsUser(request)
                    ? Results.Unauthorized()
                    : Results.Ok(
                        new
                        {
                            total_count = state.InstalledIds.Count,
                            installations = state.InstalledIds
                                .Skip((page - 1) * per_page)
                                .Take(per_page)
                                .Select(id => Describe(Known[id], request)),
                        });
            });

        app.MapGet(
            "/user/installations/{id:long}/repositories",
            (
                long id, HttpRequest request,
                GitHubStubState state) =>
            {
                state.Record(request);
                if (!IsUser(request))
                    return Results.Unauthorized();
                if (!Known.TryGetValue(id, out var installation))
                    return Results.NotFound();

                return installation.Suspended
                    ? Results.StatusCode(StatusCodes.Status403Forbidden)
                    : Results.Ok(
                        new { total_count = installation.UserRepositories, repositories = Array.Empty<object>() });
            });

        app.MapGet(
            "/app/installations/{id:long}",
            (
                long id, HttpRequest request,
                GitHubStubState state) =>
            {
                state.Record(request);
                return Known.TryGetValue(id, out var installation)
                    ? Results.Ok(Describe(installation, request))
                    : Results.NotFound();
            });

        app.MapPost(
            "/app/installations/{id:long}/access_tokens",
            (
                long id, HttpRequest request,
                GitHubStubState state) =>
            {
                state.Record(request);
                if (!Known.TryGetValue(id, out var installation))
                    return Results.NotFound();

                return installation.Suspended
                    ? Results.StatusCode(StatusCodes.Status403Forbidden)
                    : Results.Json(
                        new { token = $"{InstallationToken}-{id}", expires_at = "2099-01-01T00:00:00Z" },
                        statusCode: StatusCodes.Status201Created);
            });

        app.MapGet(
            "/installation/repositories",
            (HttpRequest request, GitHubStubState state) =>
            {
                state.Record(request);
                var installation = Known.Values.SingleOrDefault(item => HasToken(
                    request,
                    $"{InstallationToken}-{item.Id}"));
                if (installation is null)
                    return Results.Unauthorized();

                // Only the default installation has repositories that the scenarios can read.
                object[] repositories = installation.Id == DefaultInstallation
                    ? [state.Repository(BaseUrl(request)), GitOpsMixedStubEndpoints.ConsoleRepository(BaseUrl(request))]
                    : [];
                return Results.Ok(new { total_count = installation.Repositories, repositories });
            });
    }

    private static object Describe(StubInstallation installation, HttpRequest request) => new
    {
        id = installation.Id,
        account = new { id = installation.Id, login = installation.Login, type = "Organization" },
        repository_selection = "selected",
        permissions = new { contents = "read" },
        html_url = $"{BaseUrl(request)}/organizations/{installation.Login}/settings/installations/{installation.Id}",
        suspended_at = installation.Suspended ? "2026-07-11T00:00:00Z" : null,
    };

    private static bool IsUser(HttpRequest request) => HasToken(request, UserToken);

    private static bool HasToken(HttpRequest request, string token) => string.Equals(
        request.Headers.Authorization,
        $"Bearer {token}",
        StringComparison.Ordinal);

    private static string BaseUrl(HttpRequest request) => $"{request.Scheme}://{request.Host}";
}
