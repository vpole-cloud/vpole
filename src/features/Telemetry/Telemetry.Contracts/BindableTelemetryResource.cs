// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.Telemetry.Contracts;

/// <summary>
///     A resource type whose telemetry can be sent to a destination. The feature that owns the type registers one
///     instance as a singleton, and registers a named resource-group locator for the type.
///     <see cref="DeclarationKind" /> is the type's name in a GitOps manifest.
/// </summary>
public sealed record BindableTelemetryResource(
    ResourceTypeId ResourceType,
    string DeclarationKind,
    TelemetrySources Sources
);
