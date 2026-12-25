// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Pole.Observation;

public sealed record ObservationPage<TKey>(
    IReadOnlyList<TKey> Items,
    string? NextCursor
);

/// <summary>A scoped feature adapter; identity, eligibility and transactional ownership remain feature-owned.</summary>
public interface IObservationCoordination<TKey, TContext, TOwner>
    where TKey : notnull
    where TContext : class
    where TOwner : class
{
    Task ReapAsync(int limit, CancellationToken ct);

    Task<ObservationPage<TKey>> ScanAsync(
        string? cursor,
        int limit,
        CancellationToken ct);

    Task<bool> IsCurrentAsync(
        TKey key,
        TContext context,
        TOwner owner,
        CancellationToken ct);

    Task<TContext?> LoadAsync(TKey key, CancellationToken ct);

    /// <summary>Whether an observation of one context would watch exactly the same as one of the other.</summary>
    bool IsSameContext(TContext current, TContext expected);

    Task<TOwner?> ClaimAsync(
        TContext context,
        string instanceId,
        CancellationToken ct);

    Task RunAsync(
        TContext context,
        TOwner owner,
        CancellationToken ct);

    /// <summary>
    ///     False when the owner no longer had the lease: another server took it over, or nobody looked any more in the
    ///     meantime.
    /// </summary>
    Task<bool> ReleaseAsync(TOwner owner, CancellationToken ct);
}

/// <summary>One bounded demand/owner scheduler for both tenant workloads and platform discovery.</summary>
public abstract class ObservationCoordinator<TKey, TContext, TOwner>(
    IServiceScopeFactory scopes,
    bool enabled,
    int maximumSources,
    int scanBatchSize,
    ObservationWakeup wakeup,
    TimeProvider clock,
    ILogger logger
) : BackgroundService
    where TKey : notnull
    where TContext : class
    where TOwner : class
{
    private readonly string instanceId = Guid.NewGuid().ToString("N");
    private readonly Dictionary<TKey, RunningOwner> owners = [];

    /// <summary>Observations that ended by themselves soon after their start. Used by the scan only.</summary>
    private readonly Dictionary<TKey, Waiting> waiting = [];

    private string? cursor;
    protected int WaitingCount => waiting.Count;
    protected abstract IObservationCoordination<TKey, TContext, TOwner> CreateAdapter(IServiceProvider provider);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!enabled)
            return;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ScanAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    logger.LogWarning(
                        "Observation coordination failed ({FailureType}); durable interests will retry.",
                        exception.GetType().Name);
                }

                await wakeup.WaitAsync(clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            foreach (var owner in owners.Values)
                await owner.Lifetime.CancelAsync();
            try
            {
                await Task.WhenAll(owners.Values.Select(owner => owner.Task));
            }
            finally
            {
                foreach (var owner in owners.Values)
                    owner.Lifetime.Dispose();
                owners.Clear();
            }
        }
    }

    private async Task ScanAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var adapter = CreateAdapter(scope.ServiceProvider);
        await adapter.ReapAsync(scanBatchSize, ct);
        // By time only, so an entry also goes away when nobody looks at its key any more.
        foreach (var (key, wait) in waiting.ToArray())
            if (!IsRecent(wait.StartedAt))
                waiting.Remove(key);
        foreach (var (key, owner) in owners.ToArray())
            if (owner.Task.IsCompleted)
                try
                {
                    if (await owner.Task && IsRecent(owner.StartedAt))
                        waiting[key] = new Waiting(owner.Context, owner.StartedAt);
                }
                finally
                {
                    owner.Lifetime.Dispose();
                    owners.Remove(key);
                }
            else if (!await adapter.IsCurrentAsync(key, owner.Context, owner.Ownership, ct))
                await owner.Lifetime.CancelAsync();

        var page = await adapter.ScanAsync(cursor, scanBatchSize, ct);
        cursor = page.NextCursor;
        foreach (var key in page.Items)
        {
            if (owners.ContainsKey(key) || owners.Count >= maximumSources)
                continue;
            var context = await adapter.LoadAsync(key, ct);
            if (context is not null && waiting.TryGetValue(key, out var wait) &&
                adapter.IsSameContext(context, wait.Context))
                continue;
            waiting.Remove(key);
            var startedAt = clock.GetTimestamp();
            if (context is null || await adapter.ClaimAsync(context, instanceId, ct) is not { } ownership)
                continue;
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            owners.Add(
                key,
                new RunningOwner(
                    context,
                    ownership,
                    startedAt,
                    lifetime,
                    RunOwnerAsync(context, ownership, lifetime)));
        }
    }

    private bool IsRecent(long startedAt) => clock.GetElapsedTime(startedAt) < ObservationPolicy.RestartInterval;

    /// <summary>
    ///     True when the observation ended by itself: nobody stopped it and it still had its lease. An error of the
    ///     release counts as well, so a broken database causes no loop.
    /// </summary>
    private async Task<bool> RunOwnerAsync(
        TContext context,
        TOwner owner,
        CancellationTokenSource lifetime)
    {
        await using var scope = scopes.CreateAsyncScope();
        var adapter = CreateAdapter(scope.ServiceProvider);
        bool endedByItself;
        try
        {
            await adapter.RunAsync(context, owner, lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var (part, cause) = exception is ObservationFailedException failed
                ? (failed.Part.ToString(), failed.InnerException)
                : ("Start", exception);
            logger.LogWarning(
                "Observation owner stopped ({Part}: {Cause}); coverage returns to polling.",
                part,
                Describe(cause));
        }
        finally
        {
            endedByItself = !lifetime.IsCancellationRequested;
            await lifetime.CancelAsync();
            using var cleanup = new CancellationTokenSource(ObservationPolicy.CleanupTimeout, clock);
            try
            {
                endedByItself &= await adapter.ReleaseAsync(owner, cleanup.Token);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                logger.LogWarning(
                    "Observation release failed ({FailureType}); server expiry fences the owner.",
                    exception.GetType().Name);
            }

            wakeup.Notify();
        }

        return endedByItself;
    }

    /// <summary>The HTTP status that caused a failure, when the exception carries one.</summary>
    protected virtual HttpStatusCode? StatusOf(Exception exception) => (exception as HttpRequestException)?.StatusCode;

    /// <summary>Never the message: it can contain names and addresses.</summary>
    private string Describe(Exception? cause) => cause switch
    {
        null => "no complete answer",
        OperationCanceledException or TimeoutException => "timed out",
        _ when StatusOf(cause) is { } status => $"{cause.GetType().Name} {(int)status}",
        _ => cause.GetType().Name,
    };

    private sealed record RunningOwner(
        TContext Context,
        TOwner Ownership,
        long StartedAt,
        CancellationTokenSource Lifetime,
        Task<bool> Task
    );

    private sealed record Waiting(
        TContext Context,
        long StartedAt
    );
}
