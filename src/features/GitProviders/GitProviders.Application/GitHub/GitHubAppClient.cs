// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;
using Pole.Features.GitProviders.Application.Common;

namespace Pole.Features.GitProviders.Application.GitHub;

public sealed class GitHubAppClient(
    HttpClient httpClient,
    GitHubAppOptions options,
    CreateGitHubAppJwt createJwt,
    IMemoryCache cache,
    TimeProvider timeProvider
) : IGitHubAppClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<GitHubInstallation> GetInstallationAsync(
        string installationId,
        CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(
            HttpMethod.Get,
            ApiUrl($"/app/installations/{Escape(installationId)}"),
            createJwt());
        var response = await SendAsync<InstallationResponse>(request, cancellationToken);
        return MapInstallation(response) ??
            throw new GitHubApiException("GitHub returned an installation without a user or organization account.");
    }

    public async Task<ProviderPage<GitHubInstallation>> GetUserInstallationsAsync(
        string userAccessToken,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(
            HttpMethod.Get,
            ApiUrl($"/user/installations?page={page}&per_page={pageSize}"),
            userAccessToken);
        var response = await SendAsync<InstallationsResponse>(request, cancellationToken);
        var installations = response.Installations ??
            throw new GitHubApiException("GitHub returned no list of installations.");
        return new ProviderPage<GitHubInstallation>(
            installations.Select(MapInstallation).OfType<GitHubInstallation>().ToArray(),
            page,
            pageSize,
            page * pageSize < response.TotalCount);
    }

    public async Task<string> ExchangeOAuthCodeAsync(
        string code,
        string codeVerifier,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, WebUrl("/login/oauth/access_token"))
        {
            Content = new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["client_id"] = options.ClientId,
                    ["client_secret"] = options.ClientSecret,
                    ["code"] = code,
                    ["redirect_uri"] = options.OAuthCallbackUrl,
                    ["code_verifier"] = codeVerifier,
                }),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await SendAsync<OAuthTokenResponse>(request, cancellationToken);
        if (string.IsNullOrWhiteSpace(response.AccessToken))
            throw new GitHubApiException("GitHub did not return a user access token.");

        return response.AccessToken;
    }

    public async Task<GitHubInstallationAccess> GetUserInstallationAccessAsync(
        string userAccessToken,
        string installationId,
        CancellationToken cancellationToken = default)
    {
        int readable;
        try
        {
            readable = await CountUserRepositoriesAsync(userAccessToken, installationId, cancellationToken);
        }
        catch (GitHubApiException exception) when (!exception.IsRateLimited &&
                                                   exception.StatusCode is (HttpStatusCode.NotFound
                                                       or HttpStatusCode.Forbidden))
        {
            return GitHubInstallationAccess.None;
        }

        if (readable == 0)
            return GitHubInstallationAccess.None;

        // The user's repositories are a subset of the installation's, so equal counts mean the same repositories.
        return readable == await CountInstallationRepositoriesAsync(installationId, cancellationToken)
            ? GitHubInstallationAccess.AllRepositories
            : GitHubInstallationAccess.SomeRepositories;
    }

    public async Task<int> CountUserRepositoriesAsync(
        string userAccessToken,
        string installationId,
        CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(
            HttpMethod.Get,
            ApiUrl($"/user/installations/{Escape(installationId)}/repositories?per_page=1"),
            userAccessToken);
        return (await SendAsync<RepositoriesResponse>(request, cancellationToken)).TotalCount;
    }

    public async Task<int> CountInstallationRepositoriesAsync(
        string installationId,
        CancellationToken cancellationToken = default) =>
        (await GetRepositoryPageAsync(installationId, 1, 1, cancellationToken)).TotalCount;

    public async Task<ProviderPage<ProviderRepository>> GetRepositoriesAsync(
        string installationId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var response = await GetRepositoryPageAsync(installationId, page, pageSize, cancellationToken);
        var repositories = response.Repositories.Select(MapRepository).ToArray();
        return new ProviderPage<ProviderRepository>(
            repositories,
            page,
            pageSize,
            page * pageSize < response.TotalCount);
    }

    private async Task<RepositoriesResponse> GetRepositoryPageAsync(
        string installationId,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var token = await GetInstallationTokenAsync(installationId, cancellationToken);
        using var request = CreateRequest(
            HttpMethod.Get,
            ApiUrl($"/installation/repositories?page={page}&per_page={pageSize}"),
            token);
        return await SendAsync<RepositoriesResponse>(request, cancellationToken);
    }

    public async Task<ProviderRepository> GetRepositoryAsync(
        string installationId,
        string repositoryId,
        CancellationToken cancellationToken = default)
    {
        var token = await GetInstallationTokenAsync(installationId, cancellationToken);
        using var request = CreateRequest(HttpMethod.Get, ApiUrl($"/repositories/{Escape(repositoryId)}"), token);
        return MapRepository(
            await SendAsync<RepositoryResponse>(request, cancellationToken, GitHubRequestTarget.Repository));
    }

    public async Task<ProviderPage<ProviderBranch>> GetBranchesAsync(
        string installationId,
        string repositoryId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var repository = await GetRepositoryAsync(installationId, repositoryId, cancellationToken);
        var token = await GetInstallationTokenAsync(installationId, cancellationToken);
        using var request = CreateRequest(
            HttpMethod.Get,
            ApiUrl($"/repos/{EscapePath(repository.FullName)}/branches?page={page}&per_page={pageSize}"),
            token);
        var response = await SendAsync<BranchResponse[]>(request, cancellationToken);
        var branches = response.Select(branch => new ProviderBranch(branch.Name, branch.Commit.Sha, branch.Protected))
            .ToArray();
        return new ProviderPage<ProviderBranch>(branches, page, pageSize, branches.Length == pageSize);
    }

    public async Task<RepositorySourceSnapshot> GetRepositorySnapshotAsync(
        string installationId,
        string repositoryId,
        string branch,
        CancellationToken cancellationToken = default)
    {
        var repository = await GetRepositoryAsync(installationId, repositoryId, cancellationToken);
        var token = await GetInstallationTokenAsync(installationId, cancellationToken);
        var repositoryPath = EscapePath(repository.FullName);

        using var branchRequest = CreateRequest(
            HttpMethod.Get,
            ApiUrl($"/repos/{repositoryPath}/branches/{Escape(branch)}"),
            token);
        var branchResponse = await SendAsync<BranchResponse>(branchRequest, cancellationToken);

        using var commitRequest = CreateRequest(
            HttpMethod.Get,
            ApiUrl($"/repos/{repositoryPath}/git/commits/{Escape(branchResponse.Commit.Sha)}"),
            token);
        var commitResponse = await SendAsync<GitCommitResponse>(commitRequest, cancellationToken);

        using var treeRequest = CreateRequest(
            HttpMethod.Get,
            ApiUrl($"/repos/{repositoryPath}/git/trees/{Escape(commitResponse.Tree.Sha)}?recursive=1"),
            token);
        var treeResponse = await SendAsync<GitTreeResponse>(treeRequest, cancellationToken);
        var paths = treeResponse.Tree
            .Where(item => string.Equals(item.Type, "blob", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Path)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToImmutableList();

        var relevantPaths = paths.Where(IsContentRequired).Take(100).ToArray();
        var contentBuilder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in relevantPaths)
        {
            using var contentRequest = CreateRequest(
                HttpMethod.Get,
                ApiUrl(
                    $"/repos/{repositoryPath}/contents/{EscapePath(path)}" +
                    $"?ref={Uri.EscapeDataString(branchResponse.Commit.Sha)}"),
                token);
            var contentResponse = await SendAsync<ContentResponse>(contentRequest, cancellationToken);
            if (string.Equals(contentResponse.Encoding, "base64", StringComparison.OrdinalIgnoreCase))
            {
                var compact = contentResponse.Content.Replace("\n", "", StringComparison.Ordinal);
                contentBuilder[path] = Encoding.UTF8.GetString(Convert.FromBase64String(compact));
            }
        }

        return new RepositorySourceSnapshot(
            repository,
            branch,
            branchResponse.Commit.Sha,
            paths,
            contentBuilder.ToImmutable(),
            treeResponse.Truncated);
    }

    public async Task<GitHubBranchCommit> ResolveCommitAsync(
        GitHubResolveCommitRequest request,
        CancellationToken cancellationToken)
    {
        var token = await GetInstallationTokenAsync(request.Access.InstallationId, cancellationToken);
        var repositoryPath = EscapePath(request.Access.Repository.FullName);
        using var message = CreateRequest(
            HttpMethod.Get,
            ApiUrl($"/repos/{repositoryPath}/branches/{Escape(request.Branch)}"),
            token);
        var branch = await SendAsync<BranchResponse>(message, cancellationToken, GitHubRequestTarget.Ref);
        return new GitHubBranchCommit(branch.Commit.Sha, FirstLine(branch.Commit.Commit?.Message));
    }

    private static string? FirstLine(string? message)
    {
        var line = message.AsSpan().TrimStart();
        var end = line.IndexOfAny('\r', '\n');
        line = (end < 0 ? line : line[..end]).TrimEnd();
        return line.IsEmpty ? null : line.ToString();
    }

    public async Task<GitHubCommitTree> ReadCommitTreeAsync(
        GitHubReadTreeRequest request,
        CancellationToken cancellationToken)
    {
        var token = await GetInstallationTokenAsync(request.Access.InstallationId, cancellationToken);
        var repositoryPath = EscapePath(request.Access.Repository.FullName);
        using var commitRequest = CreateRequest(
            HttpMethod.Get,
            ApiUrl($"/repos/{repositoryPath}/git/commits/{Escape(request.Commit)}"),
            token);
        var commit = await SendAsync<GitCommitResponse>(commitRequest, cancellationToken, GitHubRequestTarget.Ref);
        using var treeRequest = CreateRequest(
            HttpMethod.Get,
            ApiUrl($"/repos/{repositoryPath}/git/trees/{Escape(commit.Tree.Sha)}?recursive=1"),
            token);
        var tree = await SendAsync<GitTreeResponse>(treeRequest, cancellationToken, GitHubRequestTarget.Ref);
        return new GitHubCommitTree(
            tree.Tree.Select(item => new GitHubTreeEntry(item.Path, item.Type, item.Mode)).ToArray(),
            tree.Truncated);
    }

    public async Task DownloadRepositoryArchiveAsync(
        string installationId,
        string repositoryId,
        string commitSha,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (httpClient.Timeout != Timeout.InfiniteTimeSpan)
            deadline.CancelAfter(httpClient.Timeout);

        try
        {
            await DownloadArchiveAsync(
                new ArchiveDownloadRequest(installationId, repositoryId, commitSha, destination),
                deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GitHubApiException("GitHub archive download timed out.");
        }
        catch (HttpRequestException)
        {
            throw new GitHubApiException("GitHub archive body could not be read.");
        }
    }

    private async Task DownloadArchiveAsync(ArchiveDownloadRequest download, CancellationToken cancellationToken)
    {
        var repository = await GetRepositoryAsync(download.InstallationId, download.RepositoryId, cancellationToken);
        var token = await GetInstallationTokenAsync(download.InstallationId, cancellationToken);
        var apiOrigin = new Uri(options.ApiBaseUrl);
        var uri = new Uri(ApiUrl($"/repos/{EscapePath(repository.FullName)}/tarball/{Escape(download.CommitSha)}"));

        for (var redirects = 0; redirects <= 3; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (uri.GetLeftPart(UriPartial.Authority) == apiOrigin.GetLeftPart(UriPartial.Authority))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", options.ApiVersion);
            using var response = await SendArchiveRequestAsync(request, cancellationToken);

            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var location = response.Headers.Location;
                if (location is null || redirects == 3)
                    throw new GitHubUnsafeRedirectException();

                var next = location.IsAbsoluteUri ? location : new Uri(uri, location);
                if (!IsArchiveDestination(next, apiOrigin))
                    throw new GitHubUnsafeRedirectException();

                uri = next;
                continue;
            }

            if (!response.IsSuccessStatusCode)
                throw await CreateExceptionAsync(response, GitHubRequestTarget.Ref, cancellationToken);

            await response.Content.CopyToAsync(download.Destination, cancellationToken);
            return;
        }
    }

    private async Task<HttpResponseMessage> SendArchiveRequestAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException)
        {
            // Redirect URLs may carry temporary credentials, so transport exception text is not retained.
            throw new GitHubApiException("GitHub archive download could not be reached.");
        }
    }

    private static bool IsArchiveDestination(Uri target, Uri apiOrigin) => string.IsNullOrEmpty(target.UserInfo) &&
        string.IsNullOrEmpty(target.Fragment) &&
        (target.GetLeftPart(UriPartial.Authority) == apiOrigin.GetLeftPart(UriPartial.Authority) ||
            (target.Scheme == Uri.UriSchemeHttps && target.IsDefaultPort && target.Host == "codeload.github.com"));

    private async Task<string> GetInstallationTokenAsync(string installationId, CancellationToken cancellationToken)
    {
        var cacheKey = $"github-installation-token:{installationId}";
        if (cache.TryGetValue(cacheKey, out InstallationTokenCacheEntry? cached) && cached is not null &&
            cached.ExpiresAtUtc > timeProvider.GetUtcNow().AddMinutes(5))
            return cached.Token;

        using var request = CreateRequest(
            HttpMethod.Post,
            ApiUrl($"/app/installations/{Escape(installationId)}/access_tokens"),
            createJwt());
        request.Content = JsonContent.Create(new { permissions = new { contents = "read" } });
        var response = await SendAsync<InstallationTokenResponse>(
            request,
            cancellationToken,
            GitHubRequestTarget.Installation);
        var entry = new InstallationTokenCacheEntry(response.Token, response.ExpiresAt);
        cache.Set(cacheKey, entry, response.ExpiresAt.AddMinutes(-5));
        return entry.Token;
    }

    private async Task<T> SendAsync<T>(
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        GitHubRequestTarget target = GitHubRequestTarget.Other)
    {
        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            throw new GitHubApiException("GitHub could not be reached.", innerException: exception);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw await CreateExceptionAsync(response, target, cancellationToken);

            var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
            return result ?? throw new GitHubApiException("GitHub returned an empty response.", response.StatusCode);
        }
    }

    private HttpRequestMessage CreateRequest(
        HttpMethod method,
        string url,
        string token)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", options.ApiVersion);
        return request;
    }

    private string ApiUrl(string path) => $"{options.ApiBaseUrl.TrimEnd('/')}{path}";
    private string WebUrl(string path) => $"{options.WebBaseUrl.TrimEnd('/')}{path}";

    private static async Task<GitHubApiException> CreateExceptionAsync(
        HttpResponseMessage response,
        GitHubRequestTarget target,
        CancellationToken ct)
    {
        var rateLimited = response.StatusCode == HttpStatusCode.TooManyRequests ||
            (response.StatusCode == HttpStatusCode.Forbidden && (response.Headers.RetryAfter is not null ||
                (response.Headers.TryGetValues("x-ratelimit-remaining", out var values) && values.Contains("0"))));
        if (!rateLimited && response.StatusCode == HttpStatusCode.Forbidden)
        {
            // Secondary limits can lack rate headers. Inspect only a bounded body; never retain or log its text.
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            var bytes = new byte[4096];
            var read = await body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct);
            rateLimited = Encoding.UTF8
                .GetString(bytes, 0, read)
                .Contains("rate limit", StringComparison.OrdinalIgnoreCase);
        }

        return new GitHubApiException(
            $"GitHub request failed with status {(int)response.StatusCode}.",
            response.StatusCode)
        {
            Target = target,
            IsRateLimited = rateLimited,
        };
    }

    private GitHubInstallation? MapInstallation(InstallationResponse installation) =>
        installation.Account is { Login: { } login, Type: { } type } account
            ? new GitHubInstallation(
                installation.Id.ToString(),
                account.Id.ToString(),
                login,
                type,
                installation.RepositorySelection,
                installation.Permissions ?? [],
                installation.SuspendedAt is not null,
                GitHubWebUrl(installation.HtmlUrl))
            : null;

    // The console shows this address as a link, so only an address on the configured GitHub may pass.
    private string? GitHubWebUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) && string.IsNullOrEmpty(url.UserInfo) &&
        new Uri(WebUrl("/")).IsBaseOf(url)
            ? url.AbsoluteUri
            : null;

    private static ProviderRepository MapRepository(RepositoryResponse repository) => new(
        repository.Id.ToString(),
        repository.Name,
        repository.FullName,
        repository.HtmlUrl,
        repository.Private,
        repository.DefaultBranch,
        repository.UpdatedAt);

    private static bool IsContentRequired(string path)
    {
        var fileName = Path.GetFileName(path);
        return fileName.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("package.json", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || path.EndsWith(
                ".fsproj",
                StringComparison.OrdinalIgnoreCase);
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static string EscapePath(string value) => string.Join('/', value.Split('/').Select(Uri.EscapeDataString));

    private sealed record ArchiveDownloadRequest(
        string InstallationId,
        string RepositoryId,
        string CommitSha,
        Stream Destination
    );

    private sealed record InstallationTokenCacheEntry(
        string Token,
        DateTimeOffset ExpiresAtUtc
    );

    private sealed record InstallationsResponse(
        [property: JsonPropertyName("total_count")]
        int TotalCount,
        InstallationResponse[]? Installations
    );

    private sealed record InstallationResponse(
        long Id,
        AccountResponse? Account,
        [property: JsonPropertyName("repository_selection")]
        string RepositorySelection,
        Dictionary<string, string>? Permissions,
        [property: JsonPropertyName("suspended_at")]
        DateTimeOffset? SuspendedAt,
        [property: JsonPropertyName("html_url")]
        string? HtmlUrl
    );

    private sealed record AccountResponse(
        long Id,
        string? Login,
        string? Type
    );

    private sealed record OAuthTokenResponse(
        [property: JsonPropertyName("access_token")]
        string AccessToken
    );

    private sealed record InstallationTokenResponse(
        string Token,
        [property: JsonPropertyName("expires_at")]
        DateTimeOffset ExpiresAt
    );

    private sealed record RepositoriesResponse(
        [property: JsonPropertyName("total_count")]
        int TotalCount,
        RepositoryResponse[] Repositories
    );

    private sealed record RepositoryResponse(
        long Id,
        string Name,
        [property: JsonPropertyName("full_name")]
        string FullName,
        [property: JsonPropertyName("html_url")]
        string HtmlUrl,
        bool Private,
        [property: JsonPropertyName("default_branch")]
        string DefaultBranch,
        [property: JsonPropertyName("updated_at")]
        DateTime? UpdatedAt
    );

    private sealed record BranchResponse(
        string Name,
        CommitReference Commit,
        bool Protected
    );

    private sealed record CommitReference(
        string Sha,
        CommitDetails? Commit = null
    );

    private sealed record CommitDetails(
        string? Message
    );

    private sealed record GitCommitResponse(
        GitTreeReference Tree
    );

    private sealed record GitTreeReference(
        string Sha
    );

    private sealed record GitTreeResponse(
        GitTreeItem[] Tree,
        bool Truncated
    );

    private sealed record GitTreeItem(
        string Path,
        string Type,
        string Mode
    );

    private sealed record ContentResponse(
        string Content,
        string Encoding
    );
}
