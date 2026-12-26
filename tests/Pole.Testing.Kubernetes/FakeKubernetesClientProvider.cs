// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s;
using Pole.Features.DeploymentTargets.Contracts;

namespace Pole.Testing.Kubernetes;

/// <summary>Supplies clients for one <see cref="FakeKubernetesApi"/> per deployment target.</summary>
/// <remarks>
/// Unknown targets and a missing default fail with <see cref="DeploymentTargetUnavailableException"/>,
/// as the production provider does.
/// </remarks>
public sealed class FakeKubernetesClientProvider : IKubernetesClientProvider, IDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, FakeKubernetesApi> _targets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, k8s.Kubernetes> _clients = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Exception> _failures = new(StringComparer.Ordinal);
    private readonly List<string> _requested = [];
    private string? _defaultTargetId;

    /// <summary>Target IDs requested so far, in order, including those that failed.</summary>
    public IReadOnlyList<string> RequestedTargets
    {
        get
        {
            lock (_lock)
                return _requested.ToArray();
        }
    }

    /// <summary>The number of <see cref="GetDefaultAsync"/> calls.</summary>
    public int DefaultRequests { get; private set; }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var client in _clients.Values)
                client.Dispose();
            _clients.Clear();
        }
    }

    /// <summary>Registers a target served by <paramref name="api"/>, or by a new fake.</summary>
    public FakeKubernetesApi Add(
        string targetId,
        FakeKubernetesApi? api = null,
        bool isDefault = false)
    {
        api ??= new FakeKubernetesApi();
        lock (_lock)
        {
            _targets.Add(targetId, api);
            if (isDefault)
                _defaultTargetId = targetId;
        }

        return api;
    }

    /// <summary>Makes every following request for the target throw <paramref name="failure"/>.</summary>
    public void Fail(string targetId, Exception failure)
    {
        lock (_lock)
            _failures[targetId] = failure;
    }

    public void Recover(string targetId)
    {
        lock (_lock)
            _failures.Remove(targetId);
    }

    public Task<IKubernetes> GetAsync(string deploymentTargetId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _requested.Add(deploymentTargetId);
            if (_failures.TryGetValue(deploymentTargetId, out var failure))
                return Task.FromException<IKubernetes>(failure);
            if (!_targets.TryGetValue(deploymentTargetId, out var api))
                return Task.FromException<IKubernetes>(
                    new DeploymentTargetUnavailableException(
                        deploymentTargetId,
                        DeploymentTargetUnavailableReason.NotFound));
            if (!_clients.TryGetValue(deploymentTargetId, out var client))
            {
                client = api.CreateClient();
                _clients[deploymentTargetId] = client;
            }

            return Task.FromResult<IKubernetes>(client);
        }
    }

    public Task<IKubernetes> GetForCleanupAsync(
        string deploymentTargetId,
        CancellationToken cancellationToken = default) => GetAsync(deploymentTargetId, cancellationToken);

    public Task<IKubernetes> GetDefaultAsync(CancellationToken cancellationToken = default)
    {
        string? targetId;
        lock (_lock)
        {
            DefaultRequests++;
            targetId = _defaultTargetId;
        }

        return targetId is null
            ? Task.FromException<IKubernetes>(
                new DeploymentTargetUnavailableException(null, DeploymentTargetUnavailableReason.DefaultNotConfigured))
            : GetAsync(targetId, cancellationToken);
    }
}
