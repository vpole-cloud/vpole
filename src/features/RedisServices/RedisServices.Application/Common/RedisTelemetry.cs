// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.RedisServices.Application.Common;

public static class RedisTelemetry
{
    /// <summary>The exporter's own logs are left out, because they say nothing about Redis.</summary>
    public static BindableTelemetryResource Resource { get; } = new(
        RedisResourceDeployment.ResourceType,
        "RedisService",
        new TelemetrySources(
            new NamedContainerLogs([RedisResourceDeployment.ContainerName]),
            new FixedMetricsEndpoints(
            [
                new TelemetryMetricsEndpoint(
                    RedisMetricsExporter.ContainerName,
                    RedisMetricsExporter.PortName,
                    RedisMetricsExporter.Port,
                    RedisMetricsExporter.Path),
            ]),
            ExportsOtlp: false));
}
