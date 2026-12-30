// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Quotas.Contracts;

namespace Pole.Features.RedisServices.Application.Common;

/// <summary>The requests of the Redis container and its data volume. The profile adds those of the metrics exporter.</summary>
public sealed record RedisQuotaInput(
    long RequestedCpuMillisPerInstance,
    long RequestedMemoryMiPerInstance,
    long StorageGbPerInstance,
    long Instances,
    bool IsStopped = false
)
{
    public static RedisQuotaInput Create(
        long requestedCpuMillis,
        long requestedMemoryMi,
        long storageGb,
        long instances = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(requestedCpuMillis, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(requestedMemoryMi, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(storageGb, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(instances, 1);
        return new RedisQuotaInput(requestedCpuMillis, requestedMemoryMi, storageGb, instances);
    }

    /// <summary>A deleted service uses only its volume until the erasure.</summary>
    public static RedisQuotaInput Stopped(long storageGb)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(storageGb, 1);
        return new RedisQuotaInput(0, 0, storageGb, 1, IsStopped: true);
    }
}

public sealed class RedisServiceCountQuota : Quota<RedisQuotaInput>
{
    public static QuotaKey QuotaKey { get; } = new("RedisServiceCount");

    public override QuotaKey Key => QuotaKey;
    public override string Unit => "services";
    public override long Calculate(RedisQuotaInput input) => 1;
}

public sealed class RedisQuotaProfile(
    CpuQuota cpuQuota,
    RamQuota ramQuota,
    WorkloadInstancesQuota workloadInstancesQuota,
    StorageQuota storageQuota,
    RedisServiceCountQuota serviceCountQuota
) : QuotaProfile<RedisQuotaInput>
{
    public override IReadOnlyCollection<QuotaKey> Keys { get; } =
    [
        CpuQuota.QuotaKey,
        RamQuota.QuotaKey,
        WorkloadInstancesQuota.QuotaKey,
        StorageQuota.QuotaKey,
        RedisServiceCountQuota.QuotaKey,
    ];

    public override QuotaDelta Calculate(RedisQuotaInput input)
    {
        var storage = storageQuota.Measure(new StorageQuotaInput(input.StorageGbPerInstance, input.Instances));
        if (input.IsStopped)
            return QuotaDelta.Create([storage]);

        var workload = new WorkloadQuotaInput(
            checked(input.RequestedCpuMillisPerInstance + RedisMetricsExporter.RequestedCpuMillis),
            checked(input.RequestedMemoryMiPerInstance + RedisMetricsExporter.RequestedMemoryMi),
            input.Instances);

        return QuotaDelta.Create(
        [
            cpuQuota.Measure(workload),
            ramQuota.Measure(workload),
            workloadInstancesQuota.Measure(workload),
            storage,
            serviceCountQuota.Measure(input),
        ]);
    }
}

public static class RedisQuotaResourceKey
{
    public static QuotaResourceKey Create(string redisId) => QuotaResourceKey.Create("redis-service", redisId);
}
