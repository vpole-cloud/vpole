// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using k8s;
using k8s.Autorest;

namespace Pole.Features.Core.Kubernetes;

public sealed record KubernetesListPage<T>(
    IReadOnlyList<T> Items,
    string? ResourceVersion,
    string? ContinuationToken
);

public enum KubernetesListWatchChangeKind
{
    Listed,
    Ready,
    Changed,
    Unavailable,
}

public sealed record KubernetesListWatchChange<T>(
    KubernetesListWatchChangeKind Kind,
    IReadOnlyList<T>? Items = null,
    WatchEventType? Type = null,
    T? Item = default
);

/// <summary>Independent, bounded LIST/WATCH state for one native kind and selector.</summary>
/// <remarks>
///     The API server ends every watch after its time limit. That is no outage: the watch is opened again from its last
///     version, so no event is lost and the caller notices nothing. It becomes <c>Unavailable</c> when the reopening
///     fails or brings no headers in time.
/// </remarks>
public static class KubernetesListWatch
{
    /// <summary>
    ///     A watch that ends sooner counts as an outage and waits for its retry, so a server that ends every watch early
    ///     causes no busy loop.
    /// </summary>
    private static readonly TimeSpan HealthyDuration = TimeSpan.FromSeconds(30);

    public static async IAsyncEnumerable<KubernetesListWatchChange<T>> WatchAsync<T>(
        Func<string?, CancellationToken, Task<KubernetesListPage<T>>> listPage,
        Func<string, Action<Exception>, CancellationToken, IAsyncEnumerable<(WatchEventType Type, T Item)>> watch,
        Func<T, string?> resourceVersion,
        TimeProvider clock,
        int maximumItems = 100,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        KubernetesWatchMetrics? metrics = null)
    {
        metrics ??= KubernetesWatchMetrics.Shared;
        string? version = null;
        var retry = TimeSpan.FromMilliseconds(500);
        var covered = false; // Ready was reported and no outage since.
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (version is null)
                {
                    var listed = await ListAsync(listPage, maximumItems, cancellationToken);
                    if (listed.Failure is not null)
                    {
                        metrics.Record(Recovery(listed.Failure.Value));
                        yield return new KubernetesListWatchChange<T>(KubernetesListWatchChangeKind.Unavailable);
                        await Task.Delay(retry, clock, cancellationToken);
                        retry = NextRetry(retry);
                        continue;
                    }

                    version = listed.Version!;
                    metrics.Record(KubernetesWatchOutcome.Listed);
                    yield return new KubernetesListWatchChange<T>(KubernetesListWatchChangeKind.Listed, listed.Items);
                }

                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Failure? callbackFailure = null;
                var openingState = 0; // 0 waiting, 1 opened, 2 expired. One winner prevents late false readiness.
                ITimer? watchdog = null;
                DateTimeOffset? openedAt = null;
                using var headers = KubernetesWatchHeaders.Begin(
                    () =>
                    {
                        if (Interlocked.CompareExchange(ref openingState, 1, 0) != 0)
                            return;
                        watchdog!.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                        openedAt = clock.GetUtcNow();
                        metrics.Record(KubernetesWatchOutcome.Opened);
                        opened.TrySetResult();
                    },
                    lifetime.Token);
                using var openingWatchdog = watchdog = clock.CreateTimer(
                    _ =>
                    {
                        if (Interlocked.CompareExchange(ref openingState, 2, 0) == 0)
                        {
                            metrics.Record(KubernetesWatchOutcome.StalledHeaders);
                            lifetime.Cancel();
                        }
                    },
                    null,
                    TimeSpan.FromSeconds(15),
                    Timeout.InfiniteTimeSpan);
                var events = watch(
                        version,
                        exception =>
                        {
                            callbackFailure ??= Classify(exception);
                            // SDK onError otherwise waits for EOF, even after Status410 or malformed JSON.
                            lifetime.Cancel();
                        },
                        lifetime.Token)
                    .GetAsyncEnumerator(lifetime.Token);
                Task<bool>? pending = null;
                Failure? failure = null;
                var ready = false;
                try
                {
                    pending = events.MoveNextAsync().AsTask();
                    if (await Task.WhenAny(opened.Task, pending) == opened.Task &&
                        opened.Task.IsCompletedSuccessfully && !lifetime.IsCancellationRequested)
                    {
                        ready = true;
                        if (!covered)
                            yield return new KubernetesListWatchChange<T>(KubernetesListWatchChangeKind.Ready);
                        covered = true;
                    }

                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var moved = await MoveAsync(pending);
                        pending = null;
                        failure = callbackFailure ?? moved.Failure;
                        if (failure is not null || !moved.Moved)
                            break;
                        if (!ready && opened.Task.IsCompletedSuccessfully && !lifetime.IsCancellationRequested)
                        {
                            ready = true;
                            if (!covered)
                                yield return new KubernetesListWatchChange<T>(KubernetesListWatchChangeKind.Ready);
                            covered = true;
                        }

                        var (type, item) = events.Current;
                        var nextVersion = resourceVersion(item);
                        if (string.IsNullOrEmpty(nextVersion))
                        {
                            failure = Failure.Malformed;
                            break;
                        }

                        retry = TimeSpan.FromMilliseconds(500);
                        version = nextVersion; // Opaque, local to this kind AND selector; never order versions.
                        if (type != WatchEventType.Bookmark)
                            yield return new KubernetesListWatchChange<T>(
                                KubernetesListWatchChangeKind.Changed,
                                Type: type,
                                Item: item);
                        pending = events.MoveNextAsync().AsTask();
                    }
                }
                finally
                {
                    lifetime.Cancel();
                    headers.CloseResponse();
                    if (pending is not null)
                        await MoveAsync(pending);
                    await events.DisposeAsync();
                }

                cancellationToken.ThrowIfCancellationRequested();
                // A quiet, functioning transport can expire without a bookmark or data frame.
                var healthy = openedAt is { } since && clock.GetUtcNow() - since >= HealthyDuration;
                if (healthy)
                    retry = TimeSpan.FromMilliseconds(500);
                if (openingState != 2)
                    metrics.Record(failure is { } reason ? Recovery(reason) : KubernetesWatchOutcome.Eof);
                if (covered && healthy && (failure is null or Failure.Eof))
                    continue;
                covered = false;
                yield return new KubernetesListWatchChange<T>(KubernetesListWatchChangeKind.Unavailable);
                if (failure is Failure.Expired or Failure.Malformed)
                    version = null;
                await Task.Delay(retry, clock, cancellationToken);
                retry = NextRetry(retry);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            if (cancellationToken.IsCancellationRequested)
                metrics.Record(KubernetesWatchOutcome.Cancelled);
        }
    }

    /// <summary>Reacquire an externally owned client for each stream; never dispose its shared lifetime.</summary>
    public static async IAsyncEnumerable<(WatchEventType Type, T Item)> WithClientAsync<T>(
        Func<CancellationToken, Task<IKubernetes>> currentClient,
        Func<IKubernetes, IAsyncEnumerable<(WatchEventType Type, T Item)>> watch,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var client = await currentClient(cancellationToken);
        await foreach (var item in watch(client).WithCancellation(cancellationToken))
            yield return item;
    }

    private static KubernetesWatchOutcome Recovery(Failure failure) => failure switch
    {
        Failure.Expired => KubernetesWatchOutcome.Expired,
        Failure.Malformed => KubernetesWatchOutcome.Malformed,
        Failure.Eof => KubernetesWatchOutcome.Eof,
        _ => KubernetesWatchOutcome.Unavailable,
    };

    private static TimeSpan NextRetry(TimeSpan retry) =>
        TimeSpan.FromMilliseconds(Math.Min(retry.TotalMilliseconds * 2, 30_000));

    private static async Task<MoveResult> MoveAsync(Task<bool> pending)
    {
        try
        {
            return new MoveResult(await pending);
        }
        catch (Exception exception) when (IsNativeFailure(exception))
        {
            return new MoveResult(false, Classify(exception));
        }
    }

    private static async Task<ListResult<T>> ListAsync<T>(
        Func<string?, CancellationToken, Task<KubernetesListPage<T>>> page,
        int maximumItems,
        CancellationToken ct)
    {
        try
        {
            var items = new List<T>();
            string? continuation = null;
            string? version = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                var listed = await page(continuation, ct);
                if (string.IsNullOrEmpty(listed.ResourceVersion) ||
                    (version is not null && listed.ResourceVersion != version))
                    return new ListResult<T>(null, null, Failure.Malformed);
                version = listed.ResourceVersion;
                items.AddRange(listed.Items);
                if (items.Count > maximumItems)
                    return new ListResult<T>(null, null, Failure.Unavailable);
                continuation = listed.ContinuationToken;
                if (!string.IsNullOrEmpty(continuation) && (!seen.Add(continuation) || seen.Count > 100))
                    return new ListResult<T>(null, null, Failure.Malformed);
            } while (!string.IsNullOrEmpty(continuation));

            return new ListResult<T>(items, version);
        }
        catch (Exception exception) when (IsNativeFailure(exception) && !ct.IsCancellationRequested)
        {
            return new ListResult<T>(null, null, Classify(exception));
        }
    }

    private static bool IsNativeFailure(Exception exception) => exception is HttpOperationException
        or KubernetesException or HttpRequestException or IOException or JsonException or OperationCanceledException
        or ObjectDisposedException;

    private static Failure Classify(Exception exception) => exception switch
    {
        HttpOperationException { Response.StatusCode: HttpStatusCode.Gone } => Failure.Expired,
        KubernetesException { Status.Code: 410 } => Failure.Expired,
        JsonException => Failure.Malformed,
        // The SDK wraps a quiet, empty response EOF in HttpRequestException.
        HttpRequestException { InnerException: EndOfStreamException } => Failure.Eof,
        EndOfStreamException => Failure.Eof,
        _ => Failure.Unavailable,
    };

    private enum Failure
    {
        Unavailable,
        Expired,
        Malformed,
        Eof,
    }

    private sealed record MoveResult(
        bool Moved,
        Failure? Failure = null
    );

    private sealed record ListResult<T>(
        IReadOnlyList<T>? Items,
        string? Version,
        Failure? Failure = null
    );
}
