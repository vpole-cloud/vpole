// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Pole.Features.Outbox.Application;
using Xunit;

namespace Pole.Tests.Integration.Outbox;

public sealed class OutboxMetricsTests
{
    [Fact]
    public void DeliveryCounters_UseOnlyBoundedOperationalTags()
    {
        // Tests that run in parallel publish through meters of the same name.
        var measurements = new ConcurrentQueue<MeasurementSnapshot>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == OutboxMetrics.MeterName)
                    meterListener.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<double>((
            instrument, value,
            tags, _) =>
        {
            measurements.Enqueue(new MeasurementSnapshot(instrument.Name, value, tags.ToArray()));
        });
        listener.SetMeasurementEventCallback<long>((
            instrument, value,
            tags, _) =>
        {
            measurements.Enqueue(new MeasurementSnapshot(instrument.Name, value, tags.ToArray()));
        });
        listener.Start();
        using var metrics = new OutboxMetrics();

        metrics.RecordPublished(
            "pole.resource-groups/v1/runtime-cell-ready",
            TimeSpan.FromMilliseconds(5),
            TimeSpan.FromSeconds(1));
        metrics.RecordRetry("pole.resource-groups/v1/runtime-cell-ready", TimeSpan.FromSeconds(15));
        metrics.RecordAbandoned("unknown", "UnknownEventType");
        metrics.RecordCleaned("published", 3);

        Assert.Contains(measurements, measurement => measurement.Name == "pole.outbox.messages.published");
        Assert.Contains(measurements, measurement => measurement is { Name: "pole.outbox.publish.delay", Value: 1 });
        Assert.Contains(measurements, measurement => measurement.Name == "pole.outbox.messages.retries");
        Assert.Contains(measurements, measurement => measurement.Name == "pole.outbox.messages.abandoned");
        Assert.Contains(
            measurements,
            measurement => measurement.Name == "pole.outbox.messages.cleaned" && measurement.Value == 3);
        Assert.All(
            measurements.SelectMany(measurement => measurement.Tags),
            tag => Assert.Contains(tag.Key, new[] { "event.type", "failure.code", "state" }));
    }

    private sealed record MeasurementSnapshot(
        string Name,
        double Value,
        KeyValuePair<string, object?>[] Tags
    );
}
