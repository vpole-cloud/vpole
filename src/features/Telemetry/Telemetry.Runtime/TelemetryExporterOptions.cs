// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.ComponentModel.DataAnnotations;

namespace Pole.Features.Telemetry.Runtime;

public sealed class TelemetryExporterOptions
{
    public const string Section = "Telemetry:Exporter";

    [Required] public string Image { get; set; } = TelemetryExporterSettings.DefaultImage;

    [Required] public string CleanupImage { get; set; } = TelemetryExporterSettings.DefaultCleanupImage;

    /// <summary>vPole creates it and keeps nothing else there.</summary>
    [Required]
    [RegularExpression("[a-z0-9]([-a-z0-9]{0,61}[a-z0-9])?")]
    public string Namespace { get; set; } = "vpole-telemetry-export";

    /// <summary>Without it, volumes use the default storage class of the cluster.</summary>
    public string? StorageClassName { get; set; }

    /// <summary>
    ///     Volume of each of the two pods. Every signal of a destination needs 24 MiB. It applies when the exporter is
    ///     created.
    /// </summary>
    [Range(1, 1024)]
    public int StorageGib { get; set; } = 20;

    internal TelemetryExporterSettings ToSettings() => new(
        Image,
        CleanupImage,
        Namespace,
        string.IsNullOrWhiteSpace(StorageClassName) ? null : StorageClassName,
        StorageGib);
}
