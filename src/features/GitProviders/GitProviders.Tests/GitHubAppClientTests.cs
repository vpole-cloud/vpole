// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.GitHub;
using Xunit;

namespace Pole.Features.GitProviders.Tests;

public sealed class GitHubAppClientTests
{
    [Fact]
    public async Task Repositories_ArePagedAndInstallationTokenIsRefreshedNearExpiry()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var tokenRequests = 0;
        var handler = new DelegateHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/app/installations/42/access_tokens")
            {
                tokenRequests++;
                return Json(
                    HttpStatusCode.Created,
                    $$"""
                      { "token": "installation-token-{{tokenRequests}}", "expires_at": "{{clock.GetUtcNow().AddHours(1):O}}" }
                      """);
            }

            Assert.Equal("/installation/repositories", path);
            Assert.Contains("page=2", request.RequestUri.Query);
            Assert.Contains("per_page=2", request.RequestUri.Query);
            return Json(
                HttpStatusCode.OK,
                """
                {
                  "total_count": 5,
                  "repositories": [
                    { "id": 1, "name": "one", "full_name": "org/one", "html_url": "https://github.com/org/one", "private": true, "default_branch": "main", "updated_at": "2026-07-10T10:00:00Z" },
                    { "id": 2, "name": "two", "full_name": "org/two", "html_url": "https://github.com/org/two", "private": false, "default_branch": "trunk", "updated_at": null }
                  ]
                }
                """);
        });
        var client = CreateClient(handler, clock);

        var first = await client.GetRepositoriesAsync("42", 2, 2);
        var cached = await client.GetRepositoriesAsync("42", 2, 2);

        Assert.Equal(2, first.Items.Count);
        Assert.True(first.HasMore);
        Assert.Equal("org/two", first.Items[1].FullName);
        Assert.Equal(1, tokenRequests);
        Assert.Equal(first.Page, cached.Page);
        Assert.Equal(
            first.Items.Select(repository => repository.FullName),
            cached.Items.Select(repository => repository.FullName));

        clock.Advance(TimeSpan.FromMinutes(56));
        await client.GetRepositoriesAsync("42", 2, 2);
        Assert.Equal(2, tokenRequests);
    }

    [Theory]
    [InlineData(0, 0, GitHubInstallationAccess.None)]
    [InlineData(0, 2, GitHubInstallationAccess.None)]
    [InlineData(1, 2, GitHubInstallationAccess.SomeRepositories)]
    [InlineData(2, 1, GitHubInstallationAccess.SomeRepositories)]
    [InlineData(2, 2, GitHubInstallationAccess.AllRepositories)]
    public async Task UserInstallationAccess_ComparesTheUsersRepositoriesWithTheInstallation(
        int readable,
        int installed,
        GitHubInstallationAccess expected)
    {
        var client = CreateClient(
            new DelegateHandler(request => request.RequestUri!.AbsolutePath switch
            {
                "/user/installations/42/repositories" => Json(
                    HttpStatusCode.OK,
                    Repositories(request, "user-token", readable)),
                "/app/installations/42/access_tokens" => Json(
                    HttpStatusCode.Created,
                    """{ "token": "installation-token", "expires_at": "2099-01-01T00:00:00Z" }"""),
                "/installation/repositories" => Json(
                    HttpStatusCode.OK,
                    Repositories(request, "installation-token", installed)),
                var path => throw new InvalidOperationException($"Unexpected request to {path}."),
            }));

        Assert.Equal(expected, await client.GetUserInstallationAccessAsync("user-token", "42"));

        static string Repositories(
            HttpRequestMessage request,
            string token,
            int count)
        {
            Assert.Equal(token, request.Headers.Authorization?.Parameter);
            return $$"""{ "total_count": {{count}}, "repositories": [] }""";
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task UserInstallationAccess_IsNoneWhenGitHubHidesTheInstallation(HttpStatusCode status)
    {
        var handler = new DelegateHandler(request =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("short-lived-user-token", request.Headers.Authorization?.Parameter);
            return new HttpResponseMessage(status);
        });
        var client = CreateClient(handler);

        var access = await client.GetUserInstallationAccessAsync("short-lived-user-token", "42");

        Assert.Equal(GitHubInstallationAccess.None, access);
    }

    [Fact]
    public async Task UserInstallations_ArePagedWithTheUserTokenAndKeepWhatTheChoiceNeeds()
    {
        var client = CreateClient(
            new DelegateHandler(request =>
            {
                Assert.Equal("/user/installations", request.RequestUri!.AbsolutePath);
                Assert.Equal("?page=2&per_page=3", request.RequestUri.Query);
                Assert.Equal("user-token", request.Headers.Authorization?.Parameter);
                return Json(
                    HttpStatusCode.OK,
                    """
                    {
                      "total_count": 7,
                      "installations": [
                        { "id": 1, "account": { "id": 11, "login": "org", "type": "Organization" }, "repository_selection": "selected", "permissions": { "contents": "read" }, "suspended_at": null, "html_url": "https://github.test/organizations/org/settings/installations/1" },
                        { "id": 2, "account": { "id": 12, "login": "person", "type": "User" }, "repository_selection": "all", "suspended_at": "2026-07-10T10:00:00Z" },
                        { "id": 3, "account": null, "repository_selection": "all", "permissions": {} }
                      ]
                    }
                    """);
            }));

        var installations = await client.GetUserInstallationsAsync("user-token", 2, 3);

        Assert.True(installations.HasMore);
        Assert.Collection(
            installations.Items,
            organization =>
            {
                Assert.Equal(("1", "11", "org", "Organization"), Identity(organization));
                Assert.Equal("selected", organization.RepositorySelection);
                Assert.Equal("read", organization.Permissions["contents"]);
                Assert.False(organization.IsSuspended);
                Assert.Equal("https://github.test/organizations/org/settings/installations/1", organization.WebUrl);
            },
            person =>
            {
                Assert.Equal(("2", "12", "person", "User"), Identity(person));
                Assert.Empty(person.Permissions);
                Assert.True(person.IsSuspended);
                Assert.Null(person.WebUrl);
            });

        static (string, string, string, string) Identity(GitHubInstallation installation) => (installation.Id,
            installation.AccountId, installation.AccountLogin, installation.AccountType);
    }

    [Theory]
    [InlineData(0, 1, false)]
    [InlineData(2, 1, false)]
    [InlineData(3, 1, true)]
    [InlineData(4, 2, false)]
    public async Task UserInstallations_SayWhetherGitHubHasMore(
        int total,
        int page,
        bool hasMore)
    {
        var client = CreateClient(
            new DelegateHandler(_ => Json(
                HttpStatusCode.OK,
                $$"""{ "total_count": {{total}}, "installations": [] }""")));

        Assert.Equal(hasMore, (await client.GetUserInstallationsAsync("user-token", page, 2)).HasMore);
    }

    [Theory]
    [InlineData("https://github.test/settings/installations/42", true)]
    [InlineData("http://github.test/settings/installations/42", false)]
    [InlineData("https://github.test.example/settings/installations/42", false)]
    [InlineData("https://github.test@example.test/settings/installations/42", false)]
    [InlineData("https://user@github.test/settings/installations/42", false)]
    [InlineData("https://github.test:8443/settings/installations/42", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("/settings/installations/42", false)]
    public async Task Installation_KeepsOnlyAnAddressOnTheConfiguredGitHub(string address, bool kept)
    {
        var client = CreateClient(
            new DelegateHandler(request =>
            {
                Assert.Equal("app-jwt", request.Headers.Authorization?.Parameter);
                return Json(
                    HttpStatusCode.OK,
                    $$"""
                      { "id": 42, "account": { "id": 1, "login": "org", "type": "Organization" }, "repository_selection": "all", "permissions": {}, "html_url": "{{address}}" }
                      """);
            }));

        var installation = await client.GetInstallationAsync("42");

        Assert.Equal(kept ? address : null, installation.WebUrl);
    }

    [Fact]
    public async Task Installation_WithoutAnAccountIsAGitHubFailure()
    {
        var client = CreateClient(
            new DelegateHandler(_ => Json(
                HttpStatusCode.OK,
                """{ "id": 42, "account": null, "repository_selection": "all", "permissions": {} }""")));

        await Assert.ThrowsAsync<GitHubApiException>(() => client.GetInstallationAsync("42"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Bad credentials", false)]
    [InlineData(HttpStatusCode.Forbidden, "Resource protected by organization SAML enforcement.", false)]
    [InlineData(HttpStatusCode.Forbidden, "You have exceeded a secondary rate limit.", true)]
    [InlineData(HttpStatusCode.NotFound, "Not Found", false)]
    [InlineData(HttpStatusCode.TooManyRequests, "Too many requests", true)]
    public async Task ReadingInstallationsAsTheUser_ThrowsEveryRefusalWithoutTheToken(
        HttpStatusCode status,
        string message,
        bool rateLimited)
    {
        var client = CreateClient(
            new DelegateHandler(_ => Json(status, $$"""{ "message": "{{message}} sensitive-user-token" }""")));

        await AssertRefusalAsync(() => client.GetUserInstallationsAsync("sensitive-user-token", 1, 100));
        await AssertRefusalAsync(() => client.CountUserRepositoriesAsync("sensitive-user-token", "42"));

        async Task AssertRefusalAsync(Func<Task> read)
        {
            var exception = await Assert.ThrowsAsync<GitHubApiException>(read);
            Assert.Equal(status, exception.StatusCode);
            Assert.Equal(rateLimited, exception.IsRateLimited);
            Assert.DoesNotContain("sensitive-user-token", exception.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task UserInstallationAccess_DoesNotReportARateLimitAsMissingAccess()
    {
        var client = CreateClient(
            new DelegateHandler(_ => Json(
                HttpStatusCode.Forbidden,
                """{ "message": "You have exceeded a secondary rate limit." }""")));

        var exception = await Assert.ThrowsAsync<GitHubApiException>(() =>
            client.GetUserInstallationAccessAsync("short-lived-user-token", "42"));

        Assert.True(exception.IsRateLimited);
    }

    [Fact]
    public async Task RateLimitAndNetworkFailures_AreReturnedWithoutTokenMaterial()
    {
        var handler = new DelegateHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/access_tokens", StringComparison.Ordinal))
                return Json(
                    HttpStatusCode.Created,
                    """
                    { "token": "sensitive-installation-token", "expires_at": "2026-07-10T13:00:00Z" }
                    """);

            return Json(
                HttpStatusCode.TooManyRequests,
                "{ \"message\": \"sensitive-installation-token rate limited\" }");
        });
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<GitHubApiException>(() => client.GetRepositoriesAsync("42", 1, 20));

        Assert.Equal(HttpStatusCode.TooManyRequests, exception.StatusCode);
        Assert.DoesNotContain("sensitive-installation-token", exception.ToString(), StringComparison.Ordinal);

        var networkClient = CreateClient(new ThrowingHandler());
        var networkException = await Assert.ThrowsAsync<GitHubApiException>(() =>
            networkClient.GetInstallationAsync("42"));
        Assert.Null(networkException.StatusCode);
        Assert.Equal("GitHub could not be reached.", networkException.Message);
    }

    [Fact]
    public async Task OAuthFailure_DoesNotExposeCodeClientSecretOrResponseBody()
    {
        var handler = new DelegateHandler(_ => Json(
            HttpStatusCode.InternalServerError,
            "{ \"message\": \"oauth-code test-client-secret verifier\" }"));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<GitHubApiException>(() =>
            client.ExchangeOAuthCodeAsync("oauth-code", "verifier"));
        var rendered = exception.ToString();

        Assert.DoesNotContain("oauth-code", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("test-client-secret", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("verifier", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ArchiveDownload_UsesExactCommitAndInstallationToken()
    {
        var handler = new DelegateHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/access_tokens", StringComparison.Ordinal))
                return Json(
                    HttpStatusCode.Created,
                    """
                    { "token": "installation-token", "expires_at": "2026-07-10T13:00:00Z" }
                    """);
            if (path == "/repositories/9001")
                return Json(
                    HttpStatusCode.OK,
                    """
                    { "id": 9001, "name": "sample", "full_name": "lsbV/sample", "html_url": "https://github.com/lsbV/sample", "private": true, "default_branch": "main", "updated_at": null }
                    """);

            Assert.Equal("/repos/lsbV/sample/tarball/abc123", path);
            Assert.Equal("installation-token", request.Headers.Authorization?.Parameter);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4]),
            };
        });
        var client = CreateClient(handler);
        await using var destination = new MemoryStream();

        await client.DownloadRepositoryArchiveAsync("42", "9001", "abc123", destination);

        Assert.Equal([1, 2, 3, 4], destination.ToArray());
    }

    [Theory]
    [InlineData("\"commit\":{\"message\":\"Fix the header\\r\\n\\nLong text\"},", "Fix the header")]
    [InlineData("\"commit\":{\"message\":\"\"},", null)]
    [InlineData("", null)]
    public async Task BranchCommitHasTheFirstLineOfItsMessage(string message, string? title)
    {
        const string sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var branches = 0;
        var client = CreateClient(
            new DelegateHandler(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/access_tokens", StringComparison.Ordinal))
                    return Token();
                if (path == "/repositories/9001")
                    return Repository();
                Assert.EndsWith("/branches/main", path);
                branches++;
                return Json(HttpStatusCode.OK, "{\"commit\":{" + message + "\"sha\":\"" + sha + "\"}}");
            }));

        var repository = await client.GetRepositoryAsync("42", "9001");
        var commit = await client.ResolveCommitAsync(
            new GitHubResolveCommitRequest(new GitHubRepositoryAccess("42", repository), "main"),
            CancellationToken.None);

        Assert.Equal(sha, commit.Sha);
        Assert.Equal(title, commit.Title);
        Assert.Equal(1, branches);
    }

    [Fact]
    public async Task AnalysisContentsUseResolvedCommitWhenBranchMoves()
    {
        const string sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var client = CreateClient(
            new DelegateHandler(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/access_tokens", StringComparison.Ordinal))
                    return Token();
                if (path == "/repositories/9001")
                    return Repository();
                if (path.Contains("/branches/", StringComparison.Ordinal))
                {
                    Assert.Contains("feature%2Fmanifests", request.RequestUri.OriginalString);
                    return Json(HttpStatusCode.OK, $$$"""{"name":"feature/manifests","commit":{"sha":"{{{sha}}}"}}""");
                }

                if (path.Contains("/git/commits/", StringComparison.Ordinal))
                {
                    Assert.EndsWith(sha, path);
                    return Json(HttpStatusCode.OK, """{"tree":{"sha":"tree"}}""");
                }

                if (path.Contains("/git/trees/", StringComparison.Ordinal))
                    return Json(
                        HttpStatusCode.OK,
                        """{"tree":[{"path":"Dockerfile","type":"blob","mode":"100644"}],"truncated":false}""");

                Assert.Equal($"?ref={sha}", request.RequestUri.Query);
                return Json(HttpStatusCode.OK, """{"encoding":"base64","content":"RlJPTSBhbHBpbmU="}""");
            }));

        var snapshot = await client.GetRepositorySnapshotAsync("42", "9001", "feature/manifests");
        Assert.Equal(sha, snapshot.CommitSha);
        Assert.Equal("FROM alpine", snapshot.FileContents["Dockerfile"]);
    }

    [Fact]
    public async Task ArchiveRedirectNeverForwardsInstallationTokenAcrossOrigins()
    {
        var client = CreateClient(
            new DelegateHandler(request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/access_tokens", StringComparison.Ordinal))
                    return Token();
                if (request.RequestUri.AbsolutePath == "/repositories/9001")
                    return Repository();
                if (request.RequestUri.Host == "api.test")
                {
                    Assert.Equal("installation-token", request.Headers.Authorization?.Parameter);
                    return Redirect("https://codeload.github.com/org/sample/tar.gz/sha?temporary=private");
                }

                Assert.Null(request.Headers.Authorization);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            }));
        using var destination = new MemoryStream();
        await client.DownloadRepositoryArchiveAsync("42", "9001", "sha", destination);
        Assert.Equal([1, 2, 3], destination.ToArray());
    }

    [Theory]
    [InlineData("https://untrusted.test/archive")]
    [InlineData("http://codeload.github.com/archive")]
    [InlineData("https://user:password@codeload.github.com/archive")]
    [InlineData("https://api.test/loop")]
    public async Task UnsafeAndLoopingArchiveRedirectsAreRejected(string location)
    {
        var redirects = 0;
        var client = CreateClient(
            new DelegateHandler(request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/access_tokens", StringComparison.Ordinal))
                    return Token();
                if (request.RequestUri.AbsolutePath == "/repositories/9001")
                    return Repository();

                redirects++;
                return Redirect(location);
            }));
        using var destination = new MemoryStream();
        var error = await Assert.ThrowsAsync<GitHubUnsafeRedirectException>(() =>
            client.DownloadRepositoryArchiveAsync("42", "9001", "sha", destination));
        Assert.InRange(redirects, 1, 4);
        Assert.DoesNotContain(location, error.ToString());
        Assert.Empty(destination.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForbiddenRateLimitsRemainDistinguishableFromAccessDenial(bool rateLimit)
    {
        var client = CreateClient(
            new DelegateHandler(request =>
                request.RequestUri!.AbsolutePath.EndsWith("/access_tokens", StringComparison.Ordinal)
                    ? Token()
                    : Json(
                        HttpStatusCode.Forbidden,
                        rateLimit
                            ? "{\"message\":\"You have exceeded a secondary rate limit.\"}"
                            : "{\"message\":\"Permission denied.\"}")));
        var error = await Assert.ThrowsAsync<GitHubApiException>(() => client.GetRepositoryAsync("42", "9001"));
        Assert.Equal(rateLimit, error.IsRateLimited);
        Assert.Equal(GitHubRequestTarget.Repository, error.Target);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArchiveBodyDeadlineCoversStallsAndPreservesCallerCancellation(bool callerCancels)
    {
        var content = new StallingContent();
        var client = CreateClient(
            new DelegateHandler(request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/access_tokens", StringComparison.Ordinal))
                    return Token();
                if (request.RequestUri.AbsolutePath == "/repositories/9001")
                    return Repository();

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }),
            timeout: TimeSpan.FromMilliseconds(500));
        using var destination = new MemoryStream();
        using var cancellation = new CancellationTokenSource();
        var download = client.DownloadRepositoryArchiveAsync("42", "9001", "sha", destination, cancellation.Token);
        await content.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (callerCancels)
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            await Assert.ThrowsAsync<GitHubApiException>(() => download.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    private static HttpResponseMessage Token() => Json(
        HttpStatusCode.Created,
        """{"token":"installation-token","expires_at":"2099-01-01T00:00:00Z"}""");

    private static HttpResponseMessage Repository() => Json(
        HttpStatusCode.OK,
        """
        {"id":9001,"name":"sample","full_name":"org/sample","html_url":"https://github.com/org/sample",
        "private":true,"default_branch":"main","updated_at":null}
        """);

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location);
        return response;
    }

    private static GitHubAppClient CreateClient(
        HttpMessageHandler handler,
        TimeProvider? timeProvider = null,
        TimeSpan? timeout = null)
    {
        var options = new GitHubAppOptions
        {
            Enabled = true,
            ClientId = "test-client-id",
            ClientSecret = "test-client-secret",
            AppSlug = "pole-test",
            PrivateKeyPath = "not-used.pem",
            PublicBaseUrl = "https://pole.test",
            ApiBaseUrl = "https://api.test",
            WebBaseUrl = "https://github.test",
        };
        return new GitHubAppClient(
            new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromSeconds(100) },
            options,
            () => "app-jwt",
            new MemoryCache(new MemoryCacheOptions()),
            timeProvider ?? TimeProvider.System);
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string json) => new(statusCode)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class StallingContent : HttpContent
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken ct)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class MutableTimeProvider(
        DateTimeOffset utcNow
    ) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan duration) => _utcNow += duration;
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responseFactory
    ) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(responseFactory(request));
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new HttpRequestException("network details containing a credential");
    }
}
