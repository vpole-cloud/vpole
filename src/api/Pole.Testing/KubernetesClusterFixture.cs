// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using k8s;
using Xunit;

namespace Pole.Testing;

public sealed class KubernetesClusterFixture : IAsyncLifetime
{
    private static readonly TimeSpan DeletionTimeout = TimeSpan.FromMinutes(3);
    private readonly ConcurrentQueue<PendingNamespaceDeletion> _pendingDeletions = new();
    private KubernetesLabState? _state;
    private KubernetesLabTarget? _target;

    public IKubernetes Client { get; private set; } = null!;

    public KubernetesLabTarget Target =>
        _target ?? throw new InvalidOperationException("The Kubernetes lab fixture is not initialized.");

    public KubernetesLabState State =>
        _state ?? throw new InvalidOperationException("The Kubernetes lab fixture is not initialized.");

    public TestRunIdentity Identity { get; } = TestRunIdentity.Create();

    public async Task InitializeAsync()
    {
        var selection = KubernetesLabSelection.RequireSelection();
        _target = selection.Target;
        _state = selection.State;
        Client = new Kubernetes(_target.CreateConfiguration());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Client.CoreV1.ListNamespaceAsync(cancellationToken: timeout.Token);
    }

    /// <summary>
    /// Records a namespace whose deletion was requested on <see cref="Client"/>. The API needs about the same
    /// time to remove one namespace as several at once, so the collection waits for all of them together.
    /// </summary>
    public void TrackNamespaceDeletion(string name, string uid) =>
        _pendingDeletions.Enqueue(new PendingNamespaceDeletion(name, uid));

    public async Task DisposeAsync()
    {
        try
        {
            if (!_pendingDeletions.IsEmpty)
            {
                using var timing = new TestTimings(typeof(KubernetesClusterFixture)).Measure(
                    "kubernetes.namespace.wait-deleted");
                var waits = _pendingDeletions.Select(pending => OwnedTestNamespace.WaitUntilDeletedAsync(
                        Client,
                        pending.Name,
                        pending.Uid,
                        $"on target '{Target.Key}'",
                        DeletionTimeout))
                    .ToArray();
                try
                {
                    await Task.WhenAll(waits);
                }
                catch
                {
                    throw new AggregateException(
                        "Kubernetes test namespaces were not deleted.",
                        waits.Where(wait => wait.IsFaulted).SelectMany(wait => wait.Exception!.InnerExceptions));
                }
            }
        }
        finally
        {
            Client?.Dispose();
        }
    }

    private sealed record PendingNamespaceDeletion(
        string Name,
        string Uid
    );
}
