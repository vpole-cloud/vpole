// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.GitProviders.Application.Common;

namespace Pole.Tests.Integration.Infrastructure;

public sealed class FakeGitHubAppClient : IGitHubAppClient
{
    public FakeGitHubAppClient()
    {
        const string project = """
                               <Project Sdk="Microsoft.NET.Sdk.Web">
                                 <PropertyGroup>
                                   <TargetFramework>net11.0</TargetFramework>
                                   <AssemblyName>Pole.Sample</AssemblyName>
                                 </PropertyGroup>
                               </Project>
                               """;
        Snapshot = new RepositorySourceSnapshot(
            Repository,
            "main",
            new string('a', 40),
            ["Pole.Sample.csproj", "Program.cs"],
            ImmutableDictionary<string, string>.Empty
                .WithComparers(StringComparer.OrdinalIgnoreCase)
                .Add("Pole.Sample.csproj", project),
            false);
    }

    public byte[] ArchiveBytes { get; set; } = [];

    public GitHubInstallation Installation { get; set; } = new(
        "42",
        "1001",
        "lsbV",
        "User",
        "selected",
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["contents"] = "read",
        },
        false,
        "https://github.com/settings/installations/42");

    public ProviderRepository Repository { get; set; } = new(
        "9001",
        "pole-dotnet-sample",
        "lsbV/pole-dotnet-sample",
        "https://github.com/lsbV/pole-dotnet-sample",
        true,
        "main",
        new DateTime(2026, 7, 10, 9, 0, 0, DateTimeKind.Utc));

    public RepositorySourceSnapshot Snapshot { get; set; }

    /// <summary>What the user sees on GitHub; only <see cref="Installation" /> unless a test says otherwise.</summary>
    public IReadOnlyList<GitHubInstallation>? UserInstallations { get; set; }

    public bool HasMoreUserInstallations { get; set; }
    public GitHubApiException? UserInstallationsFailure { get; set; }

    /// <summary>Repositories that the user can read, by installation; one when a test says nothing.</summary>
    public Dictionary<string, int> UserRepositories { get; } = [];

    /// <summary>All repositories by installation; one when a test says nothing.</summary>
    public Dictionary<string, int> InstallationRepositories { get; } = [];

    /// <summary>What reading a single installation throws.</summary>
    public Dictionary<string, Exception> CheckFailures { get; } = [];

    public GitHubInstallationAccess InstallationAccess { get; set; } = GitHubInstallationAccess.AllRepositories;
    public GitHubApiException? RepositoryFailure { get; set; }
    public int RepositoryCalls { get; private set; }
    public string? LastCodeVerifier { get; private set; }
    public string? LastUserAccessToken { get; private set; }

    public string? CommitTitle { get; set; }

    public Task<GitHubBranchCommit> ResolveCommitAsync(
        GitHubResolveCommitRequest request,
        CancellationToken cancellationToken) =>
        Task.FromResult(new GitHubBranchCommit(Snapshot.CommitSha, CommitTitle));

    public Task<GitHubCommitTree> ReadCommitTreeAsync(
        GitHubReadTreeRequest request,
        CancellationToken cancellationToken)
    {
        var directories = Snapshot.Paths
            .SelectMany(path =>
                Enumerable.Range(1, path.Split('/').Length - 1)
                    .Select(count => string.Join('/', path.Split('/').Take(count))))
            .Distinct(StringComparer.Ordinal);
        return Task.FromResult(
            new GitHubCommitTree(
                directories.Select(path => new GitHubTreeEntry(path, "tree", "040000"))
                    .Concat(Snapshot.Paths.Select(path => new GitHubTreeEntry(path, "blob", "100644")))
                    .ToArray(),
                Snapshot.IsTruncated));
    }

    public Task<GitHubInstallation> GetInstallationAsync(
        string installationId,
        CancellationToken cancellationToken = default)
    {
        ThrowConfiguredFailure(installationId);
        return Task.FromResult(UserInstallations?.FirstOrDefault(item => item.Id == installationId) ?? Installation);
    }

    public Task<string> ExchangeOAuthCodeAsync(
        string code,
        string codeVerifier,
        CancellationToken cancellationToken = default)
    {
        LastCodeVerifier = codeVerifier;
        return Task.FromResult("discarded-user-access-token");
    }

    public Task<ProviderPage<GitHubInstallation>> GetUserInstallationsAsync(
        string userAccessToken,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        LastUserAccessToken = userAccessToken;
        if (UserInstallationsFailure is not null)
            throw UserInstallationsFailure;
        return Task.FromResult(
            new ProviderPage<GitHubInstallation>(
                UserInstallations ?? [Installation],
                page,
                pageSize,
                HasMoreUserInstallations));
    }

    public Task<int> CountUserRepositoriesAsync(
        string userAccessToken,
        string installationId,
        CancellationToken cancellationToken = default)
    {
        LastUserAccessToken = userAccessToken;
        ThrowConfiguredFailure(installationId);
        return Task.FromResult(UserRepositories.GetValueOrDefault(installationId, 1));
    }

    public Task<int> CountInstallationRepositoriesAsync(
        string installationId,
        CancellationToken cancellationToken = default)
    {
        ThrowConfiguredFailure(installationId);
        return Task.FromResult(InstallationRepositories.GetValueOrDefault(installationId, 1));
    }

    private void ThrowConfiguredFailure(string installationId)
    {
        if (CheckFailures.TryGetValue(installationId, out var failure))
            throw failure;
    }

    public Task<GitHubInstallationAccess> GetUserInstallationAccessAsync(
        string userAccessToken,
        string installationId,
        CancellationToken cancellationToken = default)
    {
        LastUserAccessToken = userAccessToken;
        return Task.FromResult(InstallationAccess);
    }

    public Task<ProviderPage<ProviderRepository>> GetRepositoriesAsync(
        string installationId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        RepositoryCalls++;
        if (RepositoryFailure is not null)
            throw RepositoryFailure;
        return Task.FromResult(new ProviderPage<ProviderRepository>([Repository], page, pageSize, false));
    }

    public Task<ProviderRepository> GetRepositoryAsync(
        string installationId,
        string repositoryId,
        CancellationToken cancellationToken = default) => Task.FromResult(Repository);

    public Task<ProviderPage<ProviderBranch>> GetBranchesAsync(
        string installationId,
        string repositoryId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default) => Task.FromResult(
        new ProviderPage<ProviderBranch>(
            [new ProviderBranch("main", Snapshot.CommitSha, true)],
            page,
            pageSize,
            false));

    public Task<RepositorySourceSnapshot> GetRepositorySnapshotAsync(
        string installationId,
        string repositoryId,
        string branch,
        CancellationToken cancellationToken = default) => Task.FromResult(Snapshot with { Branch = branch });

    public Task DownloadRepositoryArchiveAsync(
        string installationId,
        string repositoryId,
        string commitSha,
        Stream destination,
        CancellationToken cancellationToken = default) =>
        destination.WriteAsync(ArchiveBytes, cancellationToken).AsTask();
}
