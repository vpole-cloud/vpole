// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.Telemetry.Application;

public static class TelemetryResourceTypes
{
    public static readonly ResourceTypeId Destination = ResourceTypeId.Create("pole/telemetry-destination");
}

/// <summary>Kinds as manifests name them.</summary>
public static class TelemetryDeclarationKinds
{
    public const string Destination = "TelemetryDestination";
    public const string Binding = "TelemetryBinding";
}
