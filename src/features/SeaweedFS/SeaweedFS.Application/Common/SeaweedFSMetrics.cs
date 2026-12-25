// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.SeaweedFS.Application.Common;

/// <summary>
///     A metrics listener of one component. The operator names the container port <c>&lt;component&gt;-metrics</c>.
/// </summary>
public sealed record SeaweedFSMetricsEndpoint(
    string Component,
    int Port
);

public static class SeaweedFSMetrics
{
    public static SeaweedFSMetricsEndpoint Master { get; } = new("master", 9324);
    public static SeaweedFSMetricsEndpoint Volume { get; } = new("volume", 9325);
    public static SeaweedFSMetricsEndpoint Filer { get; } = new("filer", 9326);
    public static SeaweedFSMetricsEndpoint S3 { get; } = new("s3", 9327);

    public static IReadOnlyList<SeaweedFSMetricsEndpoint> Endpoints { get; } = [Master, Volume, Filer, S3];
}
