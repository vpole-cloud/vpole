// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Secrets.Primitives;

public enum SecretBindingUsage
{
    Runtime,
    Bootstrap,
    BackupStorage,

    /// <summary>The control plane reads the granted keys to export telemetry; they are never projected.</summary>
    TelemetryExport,
}
