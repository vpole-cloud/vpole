// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics.Metrics;

namespace Pole.Observability;

/// <summary>
///     Bucket boundaries for histograms in seconds. The default boundaries of OpenTelemetry (0, 5, 10, 25, ...) suit
///     milliseconds: in seconds they put every value up to five seconds into one bucket.
/// </summary>
public static class DurationBuckets
{
    /// <summary>Requests, deliveries and queue waits: useful percentiles from one millisecond to ten seconds.</summary>
    public static InstrumentAdvice<double> Short { get; } = new()
    {
        HistogramBucketBoundaries =
        [
            0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 0.75, 1, 1.5, 2.5, 5, 10, 30, 60,
        ],
    };

    /// <summary>Background operations that take from a fraction of a second to one hour.</summary>
    public static InstrumentAdvice<double> Long { get; } = new()
    {
        HistogramBucketBoundaries =
        [
            0.01, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 1800, 3600,
        ],
    };
}
