// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Common

open System.Collections.Immutable
open Pole.Features.Telemetry.Contracts

/// CloudNativePG names the container and its metrics port, and always serves metrics, so the manifest says nothing
/// about them. The backup sidecar and the setup jobs are not declared.
[<AbstractClass; Sealed>]
type PostgresTelemetry private () =
    static let container = "postgres"

    static member val Resource =
        BindableTelemetryResource(
            PostgresResourceDeployment.ResourceType,
            "PostgresCluster",
            TelemetrySources(
                NamedContainerLogs([| container |].ToImmutableArray()),
                FixedMetricsEndpoints(
                    [| TelemetryMetricsEndpoint(container, "metrics", 9187, "/metrics") |].ToImmutableArray()
                ),
                false
            )
        )
