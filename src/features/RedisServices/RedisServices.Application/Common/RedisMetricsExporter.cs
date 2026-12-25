// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.RedisServices.Application.Common;

/// <summary>
///     The container beside Redis that serves its metrics. The manifest and the quota both take its resources from here;
///     the compute profile of a service covers only the Redis container.
/// </summary>
public static class RedisMetricsExporter
{
    public const string ContainerName = "metrics";
    public const string Image = "docker.io/oliver006/redis_exporter:v1.100.0";
    public const string PortName = "metrics";
    public const int Port = 9121;
    public const string Path = "/metrics";

    public const long RequestedCpuMillis = 10;
    public const long RequestedMemoryMi = 32;
    public const long CpuLimitMillis = 100;
    public const long MemoryLimitMi = 64;
}
