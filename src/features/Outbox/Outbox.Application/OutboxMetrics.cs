// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Pole.Observability;

namespace Pole.Features.Outbox.Application;

public sealed class OutboxMetrics : IDisposable
{
    public const string MeterName = "Pole.Outbox";
    private readonly Counter<long> _abandoned;
    private readonly Counter<long> _cleaned;

    private readonly Meter _meter = new(MeterName);
    private readonly Histogram<double> _publishDelay;
    private readonly Histogram<double> _publishDuration;
    private readonly Counter<long> _published;
    private readonly Counter<long> _retries;
    private readonly Histogram<double> _retryDelay;
    private long _abandonedCount;
    private double _oldestPendingAgeSeconds;
    private long _pendingCount;

    public OutboxMetrics()
    {
        _published = _meter.CreateCounter<long>(
            "pole.outbox.messages.published",
            description: "Number of outbox messages published.");
        _retries = _meter.CreateCounter<long>(
            "pole.outbox.messages.retries",
            description: "Number of outbox message retries scheduled.");
        _abandoned = _meter.CreateCounter<long>(
            "pole.outbox.messages.abandoned",
            description: "Number of structurally invalid outbox messages abandoned.");
        _cleaned = _meter.CreateCounter<long>(
            "pole.outbox.messages.cleaned",
            description: "Number of terminal outbox messages removed.");
        _publishDuration = _meter.CreateHistogram<double>(
            "pole.outbox.publish.duration",
            unit: "s",
            description: "Outbox publish duration.",
            advice: DurationBuckets.Short);
        _publishDelay = _meter.CreateHistogram<double>(
            "pole.outbox.publish.delay",
            unit: "s",
            description: "Time from writing an outbox message to its accepted publish, including retries.",
            advice: DurationBuckets.Short);
        _retryDelay = _meter.CreateHistogram<double>(
            "pole.outbox.retry.delay",
            unit: "s",
            description: "Scheduled outbox retry delay.");
        _meter.CreateObservableGauge(
            "pole.outbox.messages.pending",
            () => Interlocked.Read(ref _pendingCount),
            description: "Current number of pending outbox messages.");
        _meter.CreateObservableGauge(
            "pole.outbox.messages.abandoned.current",
            () => Interlocked.Read(ref _abandonedCount),
            description: "Current number of abandoned outbox messages.");
        _meter.CreateObservableGauge(
            "pole.outbox.pending.oldest_age",
            () => Volatile.Read(ref _oldestPendingAgeSeconds),
            unit: "s",
            description: "Age of the oldest pending outbox message.");
    }

    public void Dispose() => _meter.Dispose();

    public void RecordPublished(
        string eventType,
        TimeSpan duration,
        TimeSpan delay)
    {
        var tags = new TagList { { "event.type", eventType } };
        _published.Add(1, tags);
        _publishDuration.Record(duration.TotalSeconds, tags);
        _publishDelay.Record(Math.Max(0, delay.TotalSeconds), tags);
    }

    public void RecordRetry(string eventType, TimeSpan delay)
    {
        var tags = new TagList { { "event.type", eventType } };
        _retries.Add(1, tags);
        _retryDelay.Record(delay.TotalSeconds, tags);
    }

    public void RecordAbandoned(string eventType, string failureCode) => _abandoned.Add(
        1,
        new TagList
        {
            { "event.type", eventType },
            { "failure.code", failureCode },
        });

    public void RecordCleaned(string state, long count)
    {
        if (count == 0)
            return;

        _cleaned.Add(count, new TagList { { "state", state } });
    }

    public void UpdateQueueSnapshot(
        long pendingCount,
        long abandonedCount,
        TimeSpan oldestPendingAge)
    {
        Interlocked.Exchange(ref _pendingCount, pendingCount);
        Interlocked.Exchange(ref _abandonedCount, abandonedCount);
        Volatile.Write(ref _oldestPendingAgeSeconds, Math.Max(0, oldestPendingAge.TotalSeconds));
    }
}
