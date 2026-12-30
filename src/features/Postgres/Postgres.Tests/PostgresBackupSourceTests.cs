// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.FSharp.Core;
using Pole.Features.Audit.Contracts;
using Pole.Features.Backups.Contracts;
using Pole.Features.Postgres.Application.Backups;
using Pole.Features.Postgres.Application.Clusters;
using Pole.Features.Postgres.Application.Creation;
using Pole.Features.Postgres.Domain;
using Xunit;

namespace Pole.Features.Postgres.Tests;

public sealed class PostgresBackupSourceTests
{
    [Fact]
    public async Task Missing_and_unsupported_sources_are_exact_typed_outcomes()
    {
        var reads = 0;
        LoadPostgresClusterById load = (
            _, _,
            _) =>
        {
            reads++;
            return Task.FromResult<FSharpOption<PostgresCluster>>(null!);
        };
        IBackupProvider provider = new PostgresBackupProvider(null!, load, null!, null!);
        Assert.IsType<BackupSourceUnsupported>(
            (await provider.DescribeAsync(new("tenant", "other/database", "source"), default)).Value);
        Assert.Equal(0, reads);
        Assert.IsType<BackupSourceUnavailable>(
            (await provider.DescribeAsync(new("tenant", "pole/postgresql", "missing"), default)).Value);
        Assert.Equal(1, reads);
        Assert.IsType<BackupRetentionInvalid>(provider.ValidateSchedule(new("0 2 * * *", false, 0)).Value);
        Assert.IsType<BackupScheduleAccepted>(provider.ValidateSchedule(new("0 2 * * *", false, 1)).Value);
    }

    [Fact]
    public void A_restored_cluster_gets_the_name_rule_of_a_new_one()
    {
        IBackupProvider provider = new PostgresBackupProvider(null!, null!, null!, null!);
        Assert.IsType<BackupRestoreNameAccepted>(
            provider.ValidateRestoreName(new('a', PostgresName.MaximumLength)).Value);
        foreach (var refused in new[] { "", "Orders", "orders-", new string('a', PostgresName.MaximumLength + 1) })
            Assert.Equal(
                PostgresName.Rule,
                Assert.IsType<BackupRestoreNameInvalid>(provider.ValidateRestoreName(refused).Value).Rule);
    }

    [Fact]
    public async Task Describe_preserves_cancellation_instead_of_turning_it_into_a_business_failure()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        LoadPostgresClusterById load = (
            _, _,
            token) => Task.FromCanceled<FSharpOption<PostgresCluster>>(token);
        IBackupProvider provider = new PostgresBackupProvider(null!, load, null!, null!);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.DescribeAsync(
            new("tenant", "pole/postgresql", "source"),
            cancellation.Token));
    }
}
