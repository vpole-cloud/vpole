// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Postgres.Application.Common;
using Pole.Features.Quotas.Contracts;
using Xunit;

namespace Pole.Features.Postgres.Tests;

public sealed class PostgresQuotaProfileTests
{
    [Fact]
    public void Calculate_UsesResolvedRequestsExactlyOncePerInstance()
    {
        var subject = new PostgresQuotaProfile(
            new CpuQuota(),
            new RamQuota(),
            new WorkloadInstancesQuota(),
            new StorageQuota(),
            new PostgresClusterCountQuota());

        var result = subject.Calculate(PostgresQuotaInputModule.create(375, 640, 25, 2));

        Assert.Equal(750, result[CpuQuota.QuotaKey]);
        Assert.Equal(1280, result[RamQuota.QuotaKey]);
        Assert.Equal(2, result[WorkloadInstancesQuota.QuotaKey]);
        Assert.Equal(50, result[StorageQuota.QuotaKey]);
        Assert.Equal(1, result[PostgresClusterCountQuota.QuotaKey]);
    }
}
