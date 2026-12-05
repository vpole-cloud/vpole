// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s;
using k8s.Models;
using Pole.Testing;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Tests.Kubernetes;

/// <summary>
/// Runs the API contract that <see cref="FakeKubernetesApi"/> promises against the selected lab target.
/// </summary>
[Collection(KubernetesLabCollection.Name)]
[Trait(TestTraits.Layer, TestTraits.Layers.Kubernetes)]
[Trait(TestTraits.Concern, "ApiContract")]
[Trait(TestTraits.Scope, TestTraits.Scopes.SingleCluster)]
[Trait(TestTraits.Feature, "KubernetesLab")]
public sealed class KubernetesApiContractTests(
    KubernetesClusterFixture fixture
) : KubernetesApiContract, IAsyncLifetime
{
    private string? _namespace;
    private string? _uid;

    protected override IKubernetes Client => fixture.Client;
    protected override string Namespace => _namespace!;

    public async Task InitializeAsync()
    {
        // The contract creates ServiceMonitors; a target without the CRD must fail, not skip.
        if (!fixture.Target.HasCapability("monitoring"))
            throw new InvalidOperationException(
                $"Kubernetes lab target '{fixture.Target.Key}' lacks the monitoring capability the API contract needs.");
        var name = fixture.Identity.CreateNamespaceName("api");
        var created = await fixture.Client.CoreV1.CreateNamespaceAsync(
            new V1Namespace
            {
                Metadata = new V1ObjectMeta
                {
                    Name = name,
                    Labels = new Dictionary<string, string>(fixture.Identity.NamespaceLabels, StringComparer.Ordinal),
                },
            });
        (_namespace, _uid) = (name, created.Metadata.Uid);
    }

    public async Task DisposeAsync()
    {
        if (_namespace is null || _uid is null)
            return;
        if (await OwnedTestNamespace.RequestDeletionAsync(
                fixture.Client,
                _namespace,
                _uid,
                fixture.Identity,
                $"on target '{fixture.Target.Key}'"))
            fixture.TrackNamespaceDeletion(_namespace, _uid);
    }
}
