// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s;
using k8s.Models;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Testing.Tests;

/// <summary>Runs the API contract against <see cref="FakeKubernetesApi"/> in every pull request.</summary>
public sealed class FakeKubernetesApiContractTests : KubernetesApiContract, IAsyncLifetime, IDisposable
{
    private readonly k8s.Kubernetes _client = new FakeKubernetesApi()
        .RegisterCustomResource("monitoring.coreos.com", "v1", "servicemonitors", "ServiceMonitor")
        .CreateClient();

    protected override IKubernetes Client => _client;
    protected override string Namespace => "contract";

    public Task InitializeAsync() =>
        _client.CoreV1.CreateNamespaceAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = Namespace } });

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => _client.Dispose();
}
