// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.IO.Pipelines;
using System.Net;
using System.Text;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Application.Connections;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

/// <summary>Only a real connection shows how the client library behaves while an answer stalls.</summary>
public sealed class KubernetesAnswerLimitsTests : IAsyncLifetime
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(400);

    /// <summary>Longer, because it also covers the TLS connection on a busy computer.</summary>
    private static readonly TimeSpan HeadersLimit = TimeSpan.FromSeconds(2);

    /// <summary>Far above the limits of these tests, so it only ends a test that would wait forever.</summary>
    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(10);

    private readonly FakeKubernetesApi _api = new FakeKubernetesApi().AddNamespace("apps");
    private FakeKubernetesServer _server = null!;

    public async Task InitializeAsync() => _server = await FakeKubernetesServer.StartAsync(_api);

    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task Cancelled_call_of_the_shared_client_ends_although_the_answer_stalls()
    {
        var credential = Assert.IsType<CanonicalKubeconfigCredential>(
            KubeconfigCanonicalizer.Canonicalize(_server.Kubeconfig("fake"), null, CancellationToken.None).Value);
        var client = Assert.IsAssignableFrom<IKubernetes>(
            KubernetesClientSecurity.CreateForStored(credential, CancellationToken.None).Value);
        using var owned = client;
        await StallAsync();
        using var caller = new CancellationTokenSource(Limit);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(client, caller.Token));

        Assert.True(caller.IsCancellationRequested);
        Assert.IsNotType<TimeoutException>(exception.InnerException);
        await AssertNextCallWorksAsync(client);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task Stalled_body_ends_with_a_timeout(HttpStatusCode status, bool http2)
    {
        using var client = CreateClient(http2);
        await StallAsync(status);

        await AssertTimeoutAsync(() => ReadAsync(client));

        await AssertNextCallWorksAsync(client);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_headers_end_with_a_timeout(bool http2)
    {
        using var client = CreateClient(http2);
        var gate = _api.Gate(_ => true);

        await AssertTimeoutAsync(() => ReadAsync(client));

        gate.Release();
        await AssertNextCallWorksAsync(client);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Body_that_breaks_off_is_a_failed_request(bool http2)
    {
        using var client = CreateClient(http2);
        var body = await StallAsync();
        await body.CompleteAsync(new IOException("The connection was lost."));

        await Assert.ThrowsAsync<HttpRequestException>(() => ReadAsync(client));

        await AssertNextCallWorksAsync(client);
    }

    [Fact]
    public async Task Slow_body_finishes_after_more_than_the_limit()
    {
        using var client = CreateClient();
        var body = Respond(HttpStatusCode.OK);
        var writing = Task.Run(async () =>
        {
            foreach (var part in """{"metadata":{"name":"slow"}}""".Chunk(4))
            {
                await WriteAsync(body, new string(part));
                await Task.Delay(Limit / 4);
            }

            await body.CompleteAsync();
        });

        var read = await ReadAsync(client);

        Assert.Equal("slow", read.Metadata.Name);
        await writing;
    }

    [Fact]
    public async Task Quiet_watch_stays_open_and_ends_when_its_registration_closes()
    {
        using var client = CreateClient();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = KubernetesWatchHeaders.Begin(opened.SetResult, CancellationToken.None);
        await using var events = client.CoreV1.WatchListNamespacedConfigMapAsync(
                "apps",
                resourceVersion: _api.ResourceVersion.ToString())
            .GetAsyncEnumerator();
        var first = events.MoveNextAsync().AsTask();
        await opened.Task.WaitAsync(TestLimit);
        await Task.Delay(HeadersLimit + Limit);
        Assert.False(first.IsCompleted);

        using var writer = CreateClient();
        await writer.CoreV1.CreateNamespacedConfigMapAsync(
            new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "settings" } },
            "apps");
        Assert.True(await first.WaitAsync(TestLimit));
        Assert.Equal("settings", events.Current.Item2.Metadata.Name);

        var next = events.MoveNextAsync().AsTask();
        registration.CloseResponse();
        await Record.ExceptionAsync(() => next.WaitAsync(TestLimit));
        Assert.True(next.IsCompleted);
    }

    [Fact]
    public async Task Quiet_log_stream_stays_open()
    {
        using var client = CreateClient();
        var body = Respond(HttpStatusCode.OK);
        // The headers of a followed log arrive before its first line.
        await using var log = await client.CoreV1.ReadNamespacedPodLogAsync("web-1", "apps", follow: true)
            .WaitAsync(TestLimit);
        using var reader = new StreamReader(log);
        var line = reader.ReadLineAsync();
        await Task.Delay(HeadersLimit + Limit);
        Assert.False(line.IsCompleted);

        await WriteAsync(body, "ready\n");

        Assert.Equal("ready", await line.WaitAsync(TestLimit));
        await body.CompleteAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stalled_error_of_a_watch_or_log_ends_with_a_timeout(bool watch)
    {
        using var client = CreateClient();
        await StallAsync(HttpStatusCode.Forbidden);

        await AssertTimeoutAsync(async () =>
        {
            if (watch)
                await foreach (var _ in client.CoreV1.WatchListNamespacedConfigMapAsync("apps"))
                    break;
            else
                await client.CoreV1.ReadNamespacedPodLogAsync("web-1", "apps", follow: true);
        });
    }

    [Fact]
    public async Task Error_answer_keeps_its_status_and_text()
    {
        using var client = CreateClient();
        _api.Fail(_ => true, HttpStatusCode.Conflict, message: "changed meanwhile");

        var error = await Assert.ThrowsAsync<HttpOperationException>(() => ReadAsync(client));

        Assert.Equal(HttpStatusCode.Conflict, error.Response.StatusCode);
        Assert.Contains("changed meanwhile", error.Response.Content);
    }

    private k8s.Kubernetes CreateClient(bool http2 = true) => _server.CreateClient(
        http2,
        new KubernetesWatchHeaders(),
        new KubernetesAnswerLimits(HeadersLimit, Limit));

    /// <summary>Answers the next request with the start of an object and nothing after it.</summary>
    private async Task<PipeWriter> StallAsync(HttpStatusCode status = HttpStatusCode.OK)
    {
        var body = Respond(status);
        await WriteAsync(body, "{");
        return body;
    }

    private PipeWriter Respond(HttpStatusCode status)
    {
        var pipe = new Pipe();
        _api.Respond(_ => true, status, pipe.Reader.AsStream());
        return pipe.Writer;
    }

    private static async Task WriteAsync(PipeWriter body, string text) =>
        await body.WriteAsync(Encoding.UTF8.GetBytes(text));

    /// <summary>The stalled read of the library blocks its thread, so it must not run on the thread of the test.</summary>
    private static Task<V1Namespace> ReadAsync(IKubernetes client, CancellationToken cancellationToken = default) =>
        Task.Run(() => client.CoreV1.ReadNamespaceAsync("apps", cancellationToken: cancellationToken))
            .WaitAsync(TestLimit);

    private static async Task AssertTimeoutAsync(Func<Task> call)
    {
        var exception = await Assert.ThrowsAsync<TaskCanceledException>(() => Task.Run(call).WaitAsync(TestLimit));
        Assert.IsType<TimeoutException>(exception.InnerException);
    }

    private static async Task AssertNextCallWorksAsync(IKubernetes client) =>
        Assert.Equal("apps", (await ReadAsync(client)).Metadata.Name);
}
