// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using MongoDB.Driver;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;

namespace Pole.Tests.Integration.GitOps;

// Test-only immutable repository: changing content always creates a different full commit, even with the same label.
internal sealed class TestRepositorySnapshots(
    string provider = "TestRepository"
) : IRepositorySnapshotProvider
{
    public const string ConnectionId = "6b700099b213917a38c38001";
    public const string DisplayUrl = "https://example.test/repository";
    private readonly ConcurrentDictionary<string, string> heads = new();

    private readonly ConcurrentDictionary<(string Repository, string Commit), RepositoryManifestFile[]> snapshots
        = new();

    public CheckRepositoryAccessOutcome Access { get; set; } = new RepositoryAccessGranted(DisplayUrl);
    public Func<Task>? BeforeAccess { get; set; }
    public ConcurrentQueue<string> ReadCommits { get; } = new();

    public Func<ResolveRepositoryCommitRequest, CancellationToken, Task<ResolveRepositoryCommitOutcome>>?
        ResolveOverride { get; set; }

    public Func<ReadRepositorySnapshotRequest, CancellationToken, Task<ReadRepositorySnapshotOutcome>>? ReadOverride
    {
        get;
        set;
    }

    public string Provider => provider;

    public async Task<CheckRepositoryAccessOutcome> CheckAccessAsync(
        RepositorySourceReference repository,
        CancellationToken cancellationToken)
    {
        if (BeforeAccess is { } before)
            await before();
        return Access;
    }

    public Task<ResolveRepositoryCommitOutcome> ResolveCommitAsync(
        ResolveRepositoryCommitRequest request,
        CancellationToken cancellationToken) => ResolveOverride is not null
        ? ResolveOverride(request, cancellationToken)
        : Task.FromResult<ResolveRepositoryCommitOutcome>(
            heads.TryGetValue(request.Repository.ExternalRepositoryId, out var commit)
                ? new RepositoryCommitResolved(commit)
                : new RepositoryRefNotFound(request.Branch));

    public Task<ReadRepositorySnapshotOutcome> ReadSnapshotAsync(
        ReadRepositorySnapshotRequest request,
        CancellationToken cancellationToken)
    {
        ReadCommits.Enqueue(request.Commit);
        return ReadOverride is not null
            ? ReadOverride(request, cancellationToken)
            : Task.FromResult<ReadRepositorySnapshotOutcome>(
                snapshots.TryGetValue((request.Repository.ExternalRepositoryId, request.Commit), out var files)
                    ? new RepositorySnapshotRead(request.Commit, files)
                    : new RepositoryRefNotFound(request.Commit));
    }

    public Task<FenceRepositoryConnectionOutcome> FenceConnectionAsync(
        RepositorySourceReference repository,
        IClientSessionHandle session,
        CancellationToken cancellationToken) =>
        Task.FromResult<FenceRepositoryConnectionOutcome>(new RepositoryConnectionFenced());

    public string Publish(
        string repository,
        IReadOnlyList<ManifestFile> files,
        string label = "snapshot")
    {
        var commit = Convert.ToHexStringLower(
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Label = label, Files = files })))[..40];
        snapshots[(repository, commit)] = files.Select(item => new RepositoryManifestFile(item.Path, item.Content))
            .ToArray();
        heads[repository] = commit;
        return commit;
    }
}
