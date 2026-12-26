// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Telemetry.Contracts;

/// <param name="MayReplaceConfiguration">
///     False while recent changes are still collected. The turn then watches the pods and repairs what is missing.
/// </param>
public sealed record TelemetryExporterPass(
    bool MayReplaceConfiguration
);

/// <param name="RolledOut">The exporter got a new configuration.</param>
/// <param name="Settled">False while pods are being replaced, so the next turn comes soon.</param>
public sealed record TelemetryExporterPassResult(
    bool RolledOut,
    bool Settled
);

/// <summary>
///     Runs <paramref name="work" /> when the exporter needs a turn and no other server has it. An exception of the work
///     reaches the caller, and the turn is repeated later.
/// </summary>
/// <returns>Whether there was a turn.</returns>
public delegate Task<bool> RunTelemetryExporterPass(
    Func<TelemetryExporterPass, CancellationToken, Task<TelemetryExporterPassResult>> work,
    CancellationToken cancellationToken = default);
