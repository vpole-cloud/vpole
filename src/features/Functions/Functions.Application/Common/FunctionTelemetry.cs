// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.Functions.Application.Common;

public static class FunctionTelemetry
{
    /// <summary>A function has no metrics port; its own metrics and traces leave it through OTLP.</summary>
    public static BindableTelemetryResource Resource { get; } = new(
        FunctionResourceDeployment.ResourceType,
        "FunctionApp",
        new TelemetrySources(
            new NamedContainerLogs([FunctionResourceDeployment.ContainerName]),
            new NoMetricsEndpoints(),
            ExportsOtlp: true));
}
