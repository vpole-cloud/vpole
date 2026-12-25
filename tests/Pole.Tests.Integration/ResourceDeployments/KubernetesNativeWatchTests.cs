// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using k8s;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Observation;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

public sealed class KubernetesNativeWatchTests
{
    [Fact]
    public async Task Quiet_actual_SDK_watch_is_ready_before_first_frame_and_cancels_only_its_response()
    {
        using var stream = new NativeWatchTestStream();
        using var handler = new NativeWatchTestHandler(
            _ => NativeWatchTestClient.DeploymentList("opaque-list"),
            _ => stream);
        using var client = NativeWatchTestClient.Create(handler);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var changes = Changes(client, "first", cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        Assert.True(await changes.MoveNextAsync());
        Assert.Equal(KubernetesListWatchChangeKind.Listed, changes.Current.Kind);
        Assert.True(await changes.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(KubernetesListWatchChangeKind.Ready, changes.Current.Kind);
        Assert.Equal(0, stream.FramesWritten);
        cancellation.Cancel();
        await changes.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(stream.Disposed);
        // Neither the cached client nor a nonwatch request is disposed/marked ready.
        var opened = 0;
        using (KubernetesWatchHeaders.Begin(() => opened++, CancellationToken.None))
        {
            await client.AppsV1.ListNamespacedDeploymentAsync("other");
        }

        Assert.Equal(0, opened);
    }

    [Fact]
    public async Task Concurrent_watch_registrations_on_one_client_do_not_steal_readiness_or_cancellation()
    {
        using var first = new NativeWatchTestStream();
        using var second = new NativeWatchTestStream();
        using var handler = new NativeWatchTestHandler(
            _ => NativeWatchTestClient.DeploymentList("list"),
            request => request.RequestUri!.AbsolutePath.Contains("/first/", StringComparison.Ordinal) ? first : second);
        using var client = NativeWatchTestClient.Create(handler);
        using var firstCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var secondCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var a = Changes(client, "first", firstCancellation.Token).GetAsyncEnumerator();
        var b = Changes(client, "second", secondCancellation.Token).GetAsyncEnumerator();
        await Task.WhenAll(a.MoveNextAsync().AsTask(), b.MoveNextAsync().AsTask());
        await Task.WhenAll(a.MoveNextAsync().AsTask(), b.MoveNextAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(KubernetesListWatchChangeKind.Ready, a.Current.Kind);
        Assert.Equal(KubernetesListWatchChangeKind.Ready, b.Current.Kind);
        firstCancellation.Cancel();
        await a.DisposeAsync();
        Assert.True(first.Disposed);
        Assert.False(second.Disposed);
        second.Write(Frame("MODIFIED", "second-change"));
        Assert.True(await b.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("second-change", b.Current.Item!.Metadata.ResourceVersion);
        secondCancellation.Cancel();
        await b.DisposeAsync();
        Assert.True(second.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task In_band_410_or_malformed_JSON_stops_open_stream_without_waiting_for_EOF_and_relists(
        bool malformed)
    {
        using var bad = new NativeWatchTestStream();
        using var healthy = new NativeWatchTestStream();
        var lists = 0;
        var watches = 0;
        using var handler = new NativeWatchTestHandler(
            _ => NativeWatchTestClient.DeploymentList($"list-{Interlocked.Increment(ref lists)}"),
            _ => Interlocked.Increment(ref watches) == 1 ? bad : healthy);
        using var client = NativeWatchTestClient.Create(handler);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var changes = Changes(client, "first", cancellation.Token).GetAsyncEnumerator();
        await changes.MoveNextAsync();
        await changes.MoveNextAsync();
        Assert.Equal(KubernetesListWatchChangeKind.Ready, changes.Current.Kind);
        bad.Write(
            malformed
                ? "{invalid-json\n"
                : "{\"type\":\"ERROR\",\"object\":{\"apiVersion\":\"v1\",\"kind\":\"Status\",\"code\":410,\"message\":\"secret-native-canary\"}}\n");
        Assert.True(await changes.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(KubernetesListWatchChangeKind.Unavailable, changes.Current.Kind);
        Assert.True(bad.Disposed); // No server EOF was supplied.
        Assert.True(await changes.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(KubernetesListWatchChangeKind.Listed, changes.Current.Kind);
        Assert.Equal(2, lists);
        cancellation.Cancel();
        await changes.DisposeAsync();
    }

    [Fact]
    public async Task Consistent_pagination_accepts_empty_pages_and_bookmark_resumes_opaque_version_after_EOF()
    {
        using var first = new NativeWatchTestStream();
        using var second = new NativeWatchTestStream();
        var watches = 0;
        using var handler = new NativeWatchTestHandler(
            request => request.RequestUri!.Query.Contains("continue=", StringComparison.Ordinal)
                ? NativeWatchTestClient.DeploymentList(
                    "opaque/collection",
                    null,
                    new V1Deployment { Metadata = new V1ObjectMeta { ResourceVersion = "item-version" } })
                : NativeWatchTestClient.DeploymentList("opaque/collection", "next-page"),
            _ => Interlocked.Increment(ref watches) == 1 ? first : second);
        using var client = NativeWatchTestClient.Create(handler);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var changes = Changes(client, "first", cancellation.Token).GetAsyncEnumerator();
        await changes.MoveNextAsync();
        Assert.Single(changes.Current.Items!);
        await changes.MoveNextAsync();
        first.Write(Frame("BOOKMARK", "opaque/bookmark"));
        first.Complete();
        Assert.True(await changes.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(
            KubernetesListWatchChangeKind.Unavailable,
            changes.Current.Kind); // Bookmark is not an invalidation.
        Assert.True(await changes.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(KubernetesListWatchChangeKind.Ready, changes.Current.Kind);
        var watchUris = handler.Requests.Where(NativeWatchTestClient.IsWatch).ToArray();
        Assert.Contains("resourceVersion=opaque/bookmark", Uri.UnescapeDataString(watchUris[1].Query));
        Assert.Equal(2, handler.Requests.Count(uri => !NativeWatchTestClient.IsWatch(uri)));
        cancellation.Cancel();
        await changes.DisposeAsync();
    }

    [Fact]
    public async Task Inconsistent_page_versions_do_not_open_a_watch_or_claim_coverage()
    {
        using var handler = new NativeWatchTestHandler(
            request => request.RequestUri!.Query.Contains("continue=", StringComparison.Ordinal)
                ? NativeWatchTestClient.DeploymentList("different")
                : NativeWatchTestClient.DeploymentList("first", "next"),
            _ => throw new InvalidOperationException("Incomplete lists cannot watch."));
        using var client = NativeWatchTestClient.Create(handler);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var changes = Changes(client, "first", cancellation.Token).GetAsyncEnumerator();
        await changes.MoveNextAsync();
        Assert.Equal(KubernetesListWatchChangeKind.Unavailable, changes.Current.Kind);
        Assert.DoesNotContain(handler.Requests, NativeWatchTestClient.IsWatch);
        cancellation.Cancel();
        await changes.DisposeAsync();
    }

    [Fact]
    public async Task Opening_watchdog_cancels_after15s_without_headers_and_does_not_cancel_an_open_quiet_watch()
    {
        var clock = new NativeWatchTestClock();
        using var stalled = new NoWatchHeadersHandler();
        using var stalledClient = NativeWatchTestClient.Create(stalled);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var changes = Changes(stalledClient, "first", cancellation.Token, clock).GetAsyncEnumerator();
        await changes.MoveNextAsync();
        var pending = changes.MoveNextAsync().AsTask();
        await stalled.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(14));
        Assert.False(pending.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(KubernetesListWatchChangeKind.Unavailable, changes.Current.Kind);
        // The SDK can finish its enumerator before the cancelled HTTP handler unwinds.
        Assert.True(await stalled.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        cancellation.Cancel();
        await changes.DisposeAsync();

        using var stream = new NativeWatchTestStream();
        using var handler = new NativeWatchTestHandler(_ => NativeWatchTestClient.DeploymentList("list"), _ => stream);
        using var client = NativeWatchTestClient.Create(handler);
        using var openCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var open = Changes(client, "second", openCancellation.Token, clock).GetAsyncEnumerator();
        await open.MoveNextAsync();
        await open.MoveNextAsync();
        Assert.Equal(KubernetesListWatchChangeKind.Ready, open.Current.Kind);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.False(stream.Disposed);
        stream.Write(Frame("MODIFIED", "after-deadline"));
        await open.MoveNextAsync();
        Assert.Equal("after-deadline", open.Current.Item!.Metadata.ResourceVersion);
        openCancellation.Cancel();
        await open.DisposeAsync();
    }

    [Fact]
    public async Task Early_end_of_a_watch_is_an_outage_and_is_retried_after_a_growing_delay()
    {
        var clock = new NativeWatchTestClock();
        await using var watch = new RenewedWatch(clock);
        await watch.NextAsync(KubernetesListWatchChangeKind.Listed);
        await watch.NextAsync(KubernetesListWatchChangeKind.Ready);
        foreach (var delay in new[] { 500, 1000, 2000 })
        {
            clock.Advance(TimeSpan.FromSeconds(29));
            watch.Latest.Complete();
            await watch.NextAsync(KubernetesListWatchChangeKind.Unavailable);
            var opened = watch.Opened;
            var reconnect = watch.NextAsync(KubernetesListWatchChangeKind.Ready);
            clock.Advance(TimeSpan.FromMilliseconds(delay - 1));
            Assert.Equal(opened, watch.Opened);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await reconnect;
            Assert.Equal(opened + 1, watch.Opened);
        }
    }

    [Fact]
    public async Task Normal_end_of_a_watch_continues_from_the_last_version_without_a_coverage_change()
    {
        var clock = new NativeWatchTestClock();
        await using var watch = new RenewedWatch(clock);
        await watch.NextAsync(KubernetesListWatchChangeKind.Listed);
        await watch.NextAsync(KubernetesListWatchChangeKind.Ready);
        // The last end has neither an event nor a bookmark, so it repeats the version before it.
        foreach (var (written, resumed) in new[] { ("BOOKMARK", "one"), ("MODIFIED", "two"), (null, "two") })
        {
            if (written is not null)
                watch.Latest.Write(Frame(written, resumed));
            if (written == "MODIFIED")
                await watch.NextAsync(KubernetesListWatchChangeKind.Changed);
            var next = watch.NextAsync(KubernetesListWatchChangeKind.Changed);
            clock.Advance(TimeSpan.FromSeconds(300));
            var opened = watch.Opened;
            watch.Latest.Complete();
            await watch.WaitForOpenedAsync(opened + 1);
            Assert.Contains($"resourceVersion={resumed}", watch.LatestQuery);
            Assert.False(next.IsCompleted);
            // An event from the time between the two watches arrives first, and only once.
            watch.Latest.Write(Frame("MODIFIED", resumed + "-missed"));
            Assert.Equal(resumed + "-missed", (await next).Item!.Metadata.ResourceVersion);
            watch.Latest.Write(Frame("BOOKMARK", resumed));
        }

        Assert.Equal(1, watch.Lists);
    }

    [Fact]
    public async Task Observation_keeps_its_coverage_for30_minutes_while_every_watch_ends_after300s()
    {
        var clock = new NativeWatchTestClock();
        await using var watch = new RenewedWatch(clock);
        var session = new WatchSession(watch);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = new ObservationOwner(session, clock).RunAsync(0, stop.Token);
        for (var opened = 1; opened <= 6; opened++)
        {
            await watch.WaitForOpenedAsync(opened);
            // The server sees the request before the watch accepts the answer; only then may the time pass.
            watch.Latest.Write(Frame("MODIFIED", $"version-{opened}"));
            await session.WaitForChangeAsync();
            clock.Advance(TimeSpan.FromSeconds(300));
            watch.Latest.Complete();
        }

        await watch.WaitForOpenedAsync(7);
        Assert.False(run.IsCompleted);
        Assert.Equal(["controller"], session.Sources);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, 1)]
    [InlineData(HttpStatusCode.Gone, 2)]
    public async Task Failed_reopening_after_a_normal_end_reports_the_outage(HttpStatusCode status, int lists)
    {
        var clock = new NativeWatchTestClock();
        await using var watch = new RenewedWatch(clock);
        await watch.NextAsync(KubernetesListWatchChangeKind.Listed);
        await watch.NextAsync(KubernetesListWatchChangeKind.Ready);
        clock.Advance(TimeSpan.FromSeconds(300));
        watch.NextStatus = status;
        watch.Latest.Complete();
        await watch.NextAsync(KubernetesListWatchChangeKind.Unavailable);
        var recovered = watch.NextAsync(
            lists == 1 ? KubernetesListWatchChangeKind.Ready : KubernetesListWatchChangeKind.Listed);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await recovered;
        Assert.Equal(lists, watch.Lists);
    }

    [Fact]
    public async Task Stalled_reopening_after_a_normal_end_reports_the_outage_after15s()
    {
        var clock = new NativeWatchTestClock();
        await using var watch = new RenewedWatch(clock);
        await watch.NextAsync(KubernetesListWatchChangeKind.Listed);
        await watch.NextAsync(KubernetesListWatchChangeKind.Ready);
        clock.Advance(TimeSpan.FromSeconds(300));
        watch.NextStatus = null;
        watch.Latest.Complete();
        var outage = watch.NextAsync(KubernetesListWatchChangeKind.Unavailable);
        await watch.Stalled.WaitAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(14));
        Assert.False(outage.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await outage;
    }

    [Fact]
    public async Task Original_content_disposal_fault_still_disposes_response_wrapper_and_request()
    {
        var original = new TrackingContent(throws: true);
        var wrapper = new TrackingContent();
        var requestContent = new TrackingContent();
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://native-watch.test/watch?watch=true")
        {
            Content = requestContent,
        };
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = original,
            RequestMessage = request,
        };
        using var client = new HttpClient(
            new KubernetesWatchHeaders
            {
                InnerHandler = new FixedResponseHandler(response),
            });
        using var registration = KubernetesWatchHeaders.Begin(() => { }, CancellationToken.None);
        await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.Content = wrapper; // Equivalent ownership seam to the SDK's replacement wrapper.
        Assert.Throws<InvalidOperationException>(registration.CloseResponse);
        Assert.True(original.Disposed);
        Assert.True(wrapper.Disposed);
        Assert.True(requestContent.Disposed);
    }

    private static string Frame(string type, string version) =>
        $"{{\"type\":\"{type}\",\"object\":{{\"apiVersion\":\"apps/v1\",\"kind\":\"Deployment\",\"metadata\":{{\"resourceVersion\":\"{version}\"}}}}}}\n";

    private static IAsyncEnumerable<KubernetesListWatchChange<V1Deployment>> Changes(
        IKubernetes client,
        string namespaceName,
        CancellationToken ct,
        TimeProvider? clock = null) => KubernetesListWatch.WatchAsync<V1Deployment>(
        async (continuation, token) =>
        {
            var page = await client.AppsV1.ListNamespacedDeploymentAsync(
                namespaceName,
                continueParameter: continuation,
                limit: 100,
                cancellationToken: token);
            return new KubernetesListPage<V1Deployment>(
                page.Items.ToArray(),
                page.Metadata.ResourceVersion,
                page.Metadata.ContinueProperty);
        },
        (
            version, error,
            token) => client.AppsV1.WatchListNamespacedDeploymentAsync(
            namespaceName,
            allowWatchBookmarks: true,
            resourceVersion: version,
            onError: error,
            cancellationToken: token),
        item => item.Metadata.ResourceVersion,
        clock ?? TimeProvider.System,
        cancellationToken: ct);

    private sealed class WatchSession(
        RenewedWatch watch
    ) : IObservationSession
    {
        private readonly Channel<bool> changed = Channel.CreateUnbounded<bool>();
        private long version;

        public List<string?> Sources { get; } = [];

        public async Task WaitForChangeAsync() =>
            await changed.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        public async IAsyncEnumerable<ObservationChange> WatchAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var change in watch.ReadAsync(ct))
            {
                yield return change.Kind switch
                {
                    KubernetesListWatchChangeKind.Ready => new ObservationSourceReady("controller"),
                    KubernetesListWatchChangeKind.Unavailable => new ObservationSourceLost(),
                    _ => new ObservationInvalidated(),
                };
                // The owner has handled the change when it asks for the next one.
                if (change.Kind == KubernetesListWatchChangeKind.Changed)
                    changed.Writer.TryWrite(true);
            }
        }

        public Task<long?> SetSourceAsync(
            long expected,
            string? sourceId,
            CancellationToken ct)
        {
            Sources.Add(sourceId);
            return Task.FromResult<long?>(++version);
        }

        public Task<ObservationSampleResult> SampleAsync(ObservationCut cut, CancellationToken ct) =>
            Task.FromResult(ObservationSampleResult.Accepted);

        public Task<bool> RenewAsync(CancellationToken ct) => Task.FromResult(true);

        public void RecordSource(bool healthy)
        {
        }

        public void RecordSample(ObservationSampleMetric outcome, TimeSpan elapsed)
        {
        }
    }

    /// <summary>One watch whose streams the test ends; the next opening can fail or get no answer.</summary>
    private sealed class RenewedWatch : DelegatingHandler, IAsyncDisposable
    {
        private readonly CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(10));
        private readonly IAsyncEnumerator<KubernetesListWatchChange<V1Deployment>> changes;
        private readonly IKubernetes client;
        private readonly TimeProvider clock;
        private readonly SemaphoreSlim opening = new(0);
        private readonly TaskCompletionSource stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<NativeWatchTestStream> streams = [];

        public RenewedWatch(TimeProvider clock)
        {
            client = NativeWatchTestClient.Create(this);
            this.clock = clock;
            changes = ReadAsync(cancellation.Token).GetAsyncEnumerator();
        }

        public int Lists { get; private set; }
        public int Opened { get; private set; }
        public NativeWatchTestStream Latest => streams[^1];
        public string LatestQuery { get; private set; } = "";
        public Task Stalled => stalled.Task;

        /// <summary>The answer to the next opening only; null means none.</summary>
        public HttpStatusCode? NextStatus { get; set; } = HttpStatusCode.OK;

        async ValueTask IAsyncDisposable.DisposeAsync()
        {
            await cancellation.CancelAsync();
            await changes.DisposeAsync();
            client.Dispose();
            streams.ForEach(stream => stream.Dispose());
            cancellation.Dispose();
            opening.Dispose();
        }

        public IAsyncEnumerable<KubernetesListWatchChange<V1Deployment>> ReadAsync(CancellationToken ct) =>
            Changes(client, "renewed", ct, clock);

        public async Task<KubernetesListWatchChange<V1Deployment>> NextAsync(KubernetesListWatchChangeKind expected)
        {
            Assert.True(await changes.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(expected, changes.Current.Kind);
            return changes.Current;
        }

        public async Task WaitForOpenedAsync(int count)
        {
            while (Opened < count)
                Assert.True(await opening.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (!NativeWatchTestClient.IsWatch(request.RequestUri!))
            {
                Lists++;
                return Answer(new StringContent(NativeWatchTestClient.DeploymentList("list")));
            }

            var status = NextStatus;
            NextStatus = HttpStatusCode.OK;
            if (status is null)
            {
                stalled.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (status != HttpStatusCode.OK)
                return Answer(new StringContent("{}"), status!.Value);
            LatestQuery = Uri.UnescapeDataString(request.RequestUri!.Query);
            streams.Add(new NativeWatchTestStream());
            Opened++;
            opening.Release();
            return Answer(new StreamContent(Latest));

            HttpResponseMessage Answer(HttpContent content, HttpStatusCode code = HttpStatusCode.OK) =>
                new(code) { RequestMessage = request, Content = content };
        }
    }

    private sealed class TrackingContent(
        bool throws = false
    ) : StringContent("{}")
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
            if (throws)
                throw new InvalidOperationException("Expected disposal fault.");
        }
    }

    private sealed class FixedResponseHandler(
        HttpResponseMessage response
    ) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(response);
    }

    private sealed class NoWatchHeadersHandler : DelegatingHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> CancellationObserved { get; }
            = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (NativeWatchTestClient.IsWatch(request.RequestUri!))
            {
                Entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                finally
                {
                    CancellationObserved.TrySetResult(cancellationToken.IsCancellationRequested);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(NativeWatchTestClient.DeploymentList("list")),
            };
        }
    }
}
