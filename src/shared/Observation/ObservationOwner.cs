// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Threading.Channels;

namespace Pole.Observation;

/// <summary>Negative transitions fence storage immediately; positive hints coalesce behind one native read.</summary>
public sealed class ObservationOwner(
    IObservationSession session,
    TimeProvider clock
)
{
    /// <summary>
    ///     Returns when the observation has no reason to go on: its lease, its interest or its context is gone, or the
    ///     watched resource is. Throws <see cref="ObservationFailedException" /> for a failure, and the cancellation of
    ///     <paramref name="ct" />.
    /// </summary>
    public async Task RunAsync(long initialVersion, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var gate = new SemaphoreSlim(1);
        var hints = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
            });
        SourceState state = new Disconnected(initialVersion);
        var tasks = new[]
        {
            RunPartAsync(ObservationPart.Watch, PumpAsync), RunPartAsync(ObservationPart.Sample, SampleAsync),
            RunPartAsync(ObservationPart.LeaseRenewal, RenewAsync),
            RunPartAsync(ObservationPart.Sample, ConfirmAsync),
        };
        try
        {
            await Task.WhenAll(tasks);
        }
        finally
        {
            if (state is Connected connected)
            {
                await connected.Lifetime.CancelAsync();
                connected.Lifetime.Dispose();
            }
        }

        ct.ThrowIfCancellationRequested();

        // The first part that ends stops the others, whose errors are then only a consequence.
        async Task RunPartAsync(ObservationPart part, Func<Task> run)
        {
            try
            {
                await run();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException &&
                                              lifetime.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                throw exception as ObservationFailedException ?? new ObservationFailedException(part, exception);
            }
            finally
            {
                await lifetime.CancelAsync();
            }
        }

        // False when nothing was changed, because the expected state is no longer current or the store refused.
        async Task<bool> SetSourceAsync(
            string? sourceId,
            SourceState? expected = null,
            string? retrySourceId = null)
        {
            await gate.WaitAsync(lifetime.Token);
            try
            {
                // A failed old sample cannot withdraw a newly recovered source.
                if (expected is not null && !ReferenceEquals(state, expected))
                    return false;
                var version = await session.SetSourceAsync(state.Version, sourceId, lifetime.Token);
                if (version is null)
                {
                    await lifetime.CancelAsync();
                    return false;
                }

                if (state.Version == version && state is Connected == sourceId is not null &&
                    state.SourceId == (sourceId ?? retrySourceId))
                    return true;
                if (state is Connected != sourceId is not null)
                    session.RecordSource(sourceId is not null);
                if (state is Connected previous)
                {
                    await previous.Lifetime.CancelAsync();
                    previous.Lifetime.Dispose();
                }

                state = sourceId is null
                    ? new Disconnected(version.Value, retrySourceId)
                    : new Connected(
                        new ObservationCut(version.Value, sourceId),
                        CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token));
                if (sourceId is not null)
                    hints.Writer.TryWrite(true);
                return true;
            }
            finally
            {
                gate.Release();
            }
        }

        async Task PumpAsync()
        {
            await foreach (var change in session.WatchAsync(lifetime.Token))
                switch (change)
                {
                    case ObservationSourceReady ready:
                        await SetSourceAsync(ready.SourceId);
                        break;
                    case ObservationSourceLost:
                        await SetSourceAsync(null);
                        break;
                    case ObservationInvalidated invalidated:
                        await gate.WaitAsync(lifetime.Token);
                        bool matches;
                        try
                        {
                            matches = invalidated.SourceId is null || state.SourceId == invalidated.SourceId;
                            if (matches)
                                hints.Writer.TryWrite(true);
                        }
                        finally
                        {
                            gate.Release();
                        }

                        if (!matches)
                            await SetSourceAsync(null);
                        break;
                }
        }

        async Task SampleAsync()
        {
            while (await hints.Reader.WaitToReadAsync(lifetime.Token))
            {
                await Task.Delay(ObservationPolicy.CoalesceInterval, clock, lifetime.Token);
                while (hints.Reader.TryRead(out _))
                {
                }

                SourceState current;
                CancellationToken sampleToken;
                await gate.WaitAsync(lifetime.Token);
                try
                {
                    current = state;
                    sampleToken = (current as Connected)?.Lifetime.Token ?? lifetime.Token;
                }
                finally
                {
                    gate.Release();
                }

                if (current is not Connected captured)
                {
                    // The watch reports a source once, so nobody else would restore it. This hints the next sample.
                    if (current.SourceId is { } retry)
                        await SetSourceAsync(retry, current);
                    continue;
                }

                var started = Stopwatch.GetTimestamp();
                var outcome = ObservationSampleMetric.Failed;
                try
                {
                    var result = await session.SampleAsync(captured.Cut, sampleToken);
                    outcome = result == ObservationSampleResult.Accepted
                        ? ObservationSampleMetric.Accepted
                        : ObservationSampleMetric.Rejected;
                    if (result == ObservationSampleResult.BindingLost)
                        await SetSourceAsync(null, captured, captured.SourceId);
                    else if (result == ObservationSampleResult.Unavailable)
                    {
                        if (await SetSourceAsync(null, captured))
                            throw new ObservationFailedException(ObservationPart.Sample);
                    }
                    else if (result == ObservationSampleResult.OwnerLost)
                        await lifetime.CancelAsync();
                }
                catch (OperationCanceledException) when (sampleToken.IsCancellationRequested &&
                                                         !lifetime.IsCancellationRequested)
                {
                    outcome = ObservationSampleMetric.Cancelled;
                }
                catch (OperationCanceledException)
                {
                    outcome = ObservationSampleMetric.Cancelled;
                    throw;
                }
                finally
                {
                    session.RecordSample(outcome, Stopwatch.GetElapsedTime(started));
                }
            }
        }

        async Task RenewAsync()
        {
            while (true)
            {
                await Task.Delay(ObservationPolicy.RenewalInterval, clock, lifetime.Token);
                if (!await session.RenewAsync(lifetime.Token))
                {
                    await lifetime.CancelAsync();
                    return;
                }
            }
        }

        async Task ConfirmAsync()
        {
            while (true)
            {
                await Task.Delay(ObservationPolicy.ConfirmationInterval, clock, lifetime.Token);
                hints.Writer.TryWrite(true);
            }
        }
    }

    private abstract record SourceState(
        long Version,
        string? SourceId
    );

    /// <param name="Version">The version that the store returned.</param>
    /// <param name="SourceId">
    ///     The source to try again after a sample lost its binding: with the next change, or with the next confirmation.
    ///     Null after the watch itself lost its source.
    /// </param>
    private sealed record Disconnected(
        long Version,
        string? SourceId = null
    ) : SourceState(Version, SourceId);

    private sealed record Connected(
        ObservationCut Cut,
        CancellationTokenSource Lifetime
    ) : SourceState(Cut.SourceVersion, Cut.SourceId);
}
