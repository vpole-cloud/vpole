// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Testing.Tests;

public sealed class FakeKubernetesServerTests : IAsyncLifetime
{
    private FakeKubernetesServer _server = null!;

    public async Task InitializeAsync() =>
        _server = await FakeKubernetesServer.StartAsync(new FakeKubernetesApi().AddNamespace("apps"));

    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task A_kubeconfig_client_reaches_the_fake_over_tls_and_watches_it()
    {
        using var client = new k8s.Kubernetes(_server.CreateConfiguration());
        var events = new List<(WatchEventType Type, string Name)>();
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = await client.CoreV1.ListNamespacedConfigMapAsync("apps");
        using var watch = client.CoreV1.WatchListNamespacedConfigMap(
            "apps",
            resourceVersion: list.Metadata.ResourceVersion,
            onEvent: (type, item) =>
            {
                lock (events)
                    events.Add((type, item.Metadata.Name));
                seen.TrySetResult();
            });

        await client.CoreV1.CreateNamespacedConfigMapAsync(
            new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "settings" } },
            "apps");
        await seen.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("v1.35.0-fake", (await client.Version.GetCodeAsync()).GitVersion);
        Assert.NotNull(_server.Api.Get<V1ConfigMap>("apps", "settings"));
        lock (events)
            Assert.Equal([(WatchEventType.Added, "settings")], events);
    }

    [Fact]
    public async Task A_request_without_the_token_is_unauthorized()
    {
        var configuration = _server.CreateConfiguration();
        configuration.AccessToken = "other";
        using var client = new k8s.Kubernetes(configuration);

        var rejected = await Assert.ThrowsAsync<HttpOperationException>(() => client.CoreV1.ListNamespaceAsync());

        Assert.Equal(HttpStatusCode.Unauthorized, rejected.Response.StatusCode);
        Assert.Empty(_server.Api.Requests);
    }

    [Fact]
    public async Task A_disconnected_server_fails_in_transport_until_it_reconnects()
    {
        using var client = new k8s.Kubernetes(_server.CreateConfiguration());

        _server.Disconnect();
        await Assert.ThrowsAsync<HttpRequestException>(() => client.CoreV1.ListNamespaceAsync());
        _server.Reconnect();
        var namespaces = await client.CoreV1.ListNamespaceAsync();

        Assert.Equal(["apps"], namespaces.Items.Select(item => item.Metadata.Name));
    }
}
