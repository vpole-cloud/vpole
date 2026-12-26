// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics.Metrics;
using Pole.Features.Outbox.Application;
using Pole.Features.Realtime.Application;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Application.Observation;
using Pole.Features.StorageProfiles.Application.Observation;
using Xunit;

namespace Pole.Tests.Integration.Observability;

/// <summary>
///     The default boundaries of OpenTelemetry (0, 5, 10, 25, ...) suit milliseconds. A histogram in seconds that keeps
///     them puts every value up to five seconds into one bucket, so its percentiles say nothing.
/// </summary>
public sealed class DurationHistogramTests
{
    [Theory]
    [InlineData("pole.realtime.delivery.duration")]
    [InlineData("pole.realtime.commit_to_delivery.duration")]
    [InlineData("pole.outbox.publish.duration")]
    [InlineData("pole.outbox.publish.delay")]
    [InlineData("pole.observation.sample.duration")]
    [InlineData("pole.storage.observation.sample.duration")]
    public void ShortDurationsAreSeparatedFromOneMillisecondToTenSeconds(string name)
    {
        var boundaries = Boundaries(name);

        // A percentile is interpolated inside one bucket, so its error is at most the width of that bucket.
        AssertCovers(boundaries, from: 0.001, to: 10, widestStep: 2.5);
    }

    [Fact]
    public void ReconciliationsAreSeparatedUpToTheLongestClaimLease() => AssertCovers(
        Boundaries("pole.resource_deployments.reconciliation.duration"),
        from: 0.1,
        to: 3600,
        widestStep: 5);

    private static void AssertCovers(
        IReadOnlyList<double> boundaries,
        double from,
        double to,
        double widestStep)
    {
        Assert.Contains(from, boundaries);
        Assert.Contains(to, boundaries);
        var range = boundaries.Where(boundary => boundary >= from && boundary <= to).ToArray();
        Assert.All(
            range.Zip(range.Skip(1)),
            pair => Assert.InRange(pair.Second / pair.First, 1.0001, widestStep + 0.0001));
    }

    private static IReadOnlyList<double> Boundaries(string name)
    {
        var histograms = new Dictionary<string, Histogram<double>>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, _) =>
            {
                if (instrument is Histogram<double> histogram &&
                    instrument.Meter.Name.StartsWith("Pole.", StringComparison.Ordinal))
                    lock (histograms)
                        histograms[histogram.Name] = histogram;
            },
        };
        listener.Start();
        using var outbox = new OutboxMetrics();
        using var realtime = new RealtimeMetrics();
        using var deployments = new ResourceDeploymentMetrics();
        using var observations = new ResourceDeploymentObservationMetrics();
        using var storage = new StorageObservationMetrics();
        lock (histograms)
        {
            Assert.True(histograms.TryGetValue(name, out var histogram), $"No histogram is named '{name}'.");
            Assert.Equal("s", histogram.Unit);
            return histogram.Advice?.HistogramBucketBoundaries ?? [];
        }
    }
}
