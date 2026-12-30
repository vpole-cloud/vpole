// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Reflection;
using MongoDB.Bson;
using Pole.Features.Backups.Application.Archives;
using Pole.Features.Backups.Contracts;
using Pole.Features.Backups.Domain;
using Pole.Features.Secrets.Contracts;
using Xunit;

namespace Pole.Features.Backups.Tests;

public sealed class BackupCatalogReadLimitTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Reads_of_one_tenant_wait_for_their_turn_and_do_not_delay_another_tenant()
    {
        using var limit = new BackupCatalogReadLimit();
        var provider = DispatchProxy.Create<IBackupProvider, PendingCatalogs>();
        var pending = (PendingCatalogs)(object)provider;
        var access = new BackupArchiveAccess(ReadSecret, (_, _) => throw new InvalidOperationException(), limit);

        var admitted = Enumerable
            .Range(0, BackupCatalogReadLimit.ReadsPerTenant + BackupCatalogReadLimit.WaitingPerTenant)
            .Select(_ => access.ListAsync(Archive("tenant-a"), provider, CancellationToken.None))
            .ToArray();
        var tooMany = await access.ListAsync(Archive("tenant-a"), provider, CancellationToken.None).WaitAsync(Soon);

        Assert.IsType<BackupCatalogTimeout>(tooMany.Value);
        Assert.Equal(BackupCatalogReadLimit.ReadsPerTenant, pending.Started);

        var other = access.ListAsync(Archive("tenant-b"), provider, CancellationToken.None);
        Assert.Equal(BackupCatalogReadLimit.ReadsPerTenant + 1, pending.Started);

        pending.AnswerAll();
        Assert.IsType<BackupCatalogContents>((await other.WaitAsync(Soon)).Value);
        Assert.All(
            await Task.WhenAll(admitted).WaitAsync(Soon),
            outcome => Assert.IsType<BackupCatalogContents>(outcome.Value));
    }

    private static Task<ReadConsumerSecretValuesOutcome> ReadSecret(
        ConsumerSecretAccessRequest request,
        CancellationToken ct) => Task.FromResult<ReadConsumerSecretValuesOutcome>(
        new ConsumerSecretValues(ImmutableDictionary<string, string>.Empty.Add("id", "access").Add("key", "secret")));

    private static BackupArchive Archive(string tenantId) => BackupArchive.Create(
        Id(),
        tenantId,
        Id(),
        Id(),
        new("service", Id(), "source", 1, "17", 10, 1),
        new("https://storage.example", "bucket", "", Id(), "id", "key"),
        new(
            Id(),
            Id(),
            Id(),
            Id(),
            "namespace",
            Id(),
            Id(),
            new(Id(), "Disk", "SSD", "Standard"),
            new(Id(), "Database", 250, 256)),
        new BackupHistoryStart(Id(), new("trace", "correlation")),
        DateTime.UtcNow);

    private static string Id() => ObjectId.GenerateNewId().ToString();

    /// <summary>A provider that only lists copies, and answers when the test says so.</summary>
    public class PendingCatalogs : DispatchProxy
    {
        private readonly TaskCompletionSource<ReadBackupCatalogOutcome> _answer = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        private int _started;

        public int Started => Volatile.Read(ref _started);

        public void AnswerAll() => _answer.SetResult(new BackupCatalogContents([]));

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            Assert.Equal(nameof(IBackupProvider.ListAsync), method?.Name);
            Interlocked.Increment(ref _started);
            return _answer.Task;
        }
    }
}
