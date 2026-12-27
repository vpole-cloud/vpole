// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Telemetry.Contracts;
using Pole.Features.WebServices.Application.Common;

namespace Pole.Features.WebServices.Application.Telemetry;

public static class WebServiceTelemetry
{
    /// <summary>The container is named after the service, so it has no fixed name.</summary>
    public static BindableTelemetryResource Resource { get; } = new(
        WebServiceResourceDeployment.ResourceType,
        "WebService",
        new TelemetrySources(new EveryContainerLogs(), new MetricsEndpointsPerResource(), ExportsOtlp: true));
}
