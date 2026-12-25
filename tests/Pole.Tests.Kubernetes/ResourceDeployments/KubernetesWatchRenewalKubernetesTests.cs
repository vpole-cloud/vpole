// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Testing;
using Pole.Testing.Kubernetes;
using Xunit;
using KubernetesClient = k8s.Kubernetes;

namespace Pole.Tests.Kubernetes.ResourceDeployments;

[Trait("Layer", "Kubernetes")]
[Trait("Concern", "Feature")]
[Trait("Scope", "SingleCluster")]
[Trait("Feature", "ResourceDeployments")]
public sealed class KubernetesWatchRenewalKubernetesTests(
    KubernetesClusterFixture fixture
) : KubernetesIntegrationTestBase(fixture)
{
    /// <summary>Just above the shortest time after which an end counts as normal.</summary>
    private const int WatchSeconds = 35;

    [KubernetesFact]
    public async Task Watch_that_the_server_ends_after_its_time_limit_continues_without_an_outage()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var client = new KubernetesClient(Target.CreateConfiguration(), KubernetesAnswerLimits.CreateHandlers());
        var reopened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watches = 0;
        var changes = KubernetesListWatch.WatchAsync<V1ConfigMap>(
                async (continuation, token) =>
                {
                    var page = await client.CoreV1.ListNamespacedConfigMapAsync(
                        NamespaceName,
                        fieldSelector: "metadata.name=watched",
                        continueParameter: continuation,
                        cancellationToken: token);
                    return new KubernetesListPage<V1ConfigMap>(
                        page.Items.ToArray(),
                        page.Metadata.ResourceVersion,
                        page.Metadata.ContinueProperty);
                },
                (
                    version, error,
                    token) =>
                {
                    if (Interlocked.Increment(ref watches) == 2)
                        reopened.TrySetResult();
                    return client.CoreV1.WatchListNamespacedConfigMapAsync(
                        NamespaceName,
                        allowWatchBookmarks: true,
                        fieldSelector: "metadata.name=watched",
                        resourceVersion: version,
                        timeoutSeconds: WatchSeconds,
                        onError: error,
                        cancellationToken: token);
                },
                item => item.Metadata.ResourceVersion,
                TimeProvider.System,
                cancellationToken: deadline.Token)
            .GetAsyncEnumerator(deadline.Token);
        try
        {
            Assert.Equal(KubernetesListWatchChangeKind.Listed, await NextAsync());
            Assert.Equal(KubernetesListWatchChangeKind.Ready, await NextAsync());
            var next = NextAsync();
            await reopened.Task.WaitAsync(deadline.Token);
            Assert.False(next.IsCompleted); // Neither the end nor the reopening is reported.
            await client.CoreV1.CreateNamespacedConfigMapAsync(
                new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "watched" } },
                NamespaceName,
                cancellationToken: deadline.Token);
            Assert.Equal(KubernetesListWatchChangeKind.Changed, await next);
            Assert.Equal("watched", changes.Current.Item!.Metadata.Name);
        }
        finally
        {
            await deadline.CancelAsync();
            await changes.DisposeAsync();
        }

        async Task<KubernetesListWatchChangeKind> NextAsync()
        {
            Assert.True(await changes.MoveNextAsync());
            return changes.Current.Kind;
        }
    }
}
