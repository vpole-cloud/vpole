// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.SeaweedFS.Application.Common;

public static class SeaweedFSTelemetry
{
    /// <summary>
    ///     The operator names each container after its component. The pods of the PostgreSQL metadata cluster carry the
    ///     same identity labels, but they are an internal part and are not declared.
    /// </summary>
    public static BindableTelemetryResource Resource { get; } = new(
        SeaweedFSResourceDeployment.ResourceType,
        SeaweedFSResourceDeployment.GitOpsKind,
        new TelemetrySources(
            new NamedContainerLogs([.. SeaweedFSMetrics.Endpoints.Select(endpoint => endpoint.Component)]),
            new FixedMetricsEndpoints(
            [
                .. SeaweedFSMetrics.Endpoints.Select(endpoint => new TelemetryMetricsEndpoint(
                    endpoint.Component,
                    endpoint.PortName,
                    endpoint.Port,
                    SeaweedFSMetrics.Path)),
            ]),
            ExportsOtlp: false));
}
