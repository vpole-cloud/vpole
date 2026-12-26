// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;

namespace Pole.Testing;

/// <summary>
/// Deletes a namespace created by the current test run and waits until the API no longer serves it.
/// </summary>
/// <remarks>
/// The UID and ownership labels are verified before deletion, and the delete request carries a UID
/// precondition. Once the namespace is terminating no new pods can be admitted, so the remaining
/// pods are deleted immediately instead of waiting for their termination grace periods. Tests that
/// verify graceful shutdown must observe it before disposal.
/// </remarks>
public static class OwnedTestNamespace
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(1);

    public static async Task DeleteAsync(
        IKubernetes client,
        string name,
        string uid,
        TestRunIdentity identity,
        string location,
        TimeSpan timeout,
        TestTimings? timings = null,
        CancellationToken cancellationToken = default)
    {
        if (!await RequestDeletionAsync(client, name, uid, identity, location, timings, cancellationToken))
            return;
        using (Measure(timings, "kubernetes.namespace.wait-deleted"))
        {
            await WaitUntilDeletedAsync(client, name, uid, location, timeout, cancellationToken);
        }
    }

    /// <summary>
    /// Verifies ownership, requests deletion with a UID precondition and expedites the remaining pods.
    /// </summary>
    /// <returns><see langword="false"/> when the namespace was already gone.</returns>
    public static async Task<bool> RequestDeletionAsync(
        IKubernetes client,
        string name,
        string uid,
        TestRunIdentity identity,
        string location,
        TestTimings? timings = null,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestTimeout);
        V1Namespace existing;
        try
        {
            existing = await client.CoreV1.ReadNamespaceAsync(name, cancellationToken: deadline.Token);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        if (!IsOwned(existing, uid, identity))
            throw new InvalidOperationException(
                $"Refusing to delete namespace '{name}' {location} because its UID or ownership labels changed.");

        using (Measure(timings, "kubernetes.namespace.delete-request"))
        {
            try
            {
                await client.CoreV1.DeleteNamespaceAsync(
                    name,
                    new V1DeleteOptions { Preconditions = new V1Preconditions { Uid = uid } },
                    cancellationToken: deadline.Token);
            }
            catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }
        }

        using (Measure(timings, "kubernetes.namespace.expedite-pods"))
        {
            await ExpeditePodsAsync(client, name, deadline.Token);
        }

        return true;
    }

    /// <summary>Waits until the namespace with this UID is no longer served.</summary>
    public static async Task WaitUntilDeletedAsync(
        IKubernetes client,
        string name,
        string uid,
        string location,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            while (await ReadCurrentAsync(client, name, uid, deadline.Token) is not null)
                await Task.Delay(PollInterval, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested &&
                                                 !cancellationToken.IsCancellationRequested)
        {
            throw NotDeleted(name, location, timeout);
        }
    }

    /// <summary>
    /// Waits until a namespace whose deletion the product under test requested is no longer served.
    /// </summary>
    /// <remarks>
    /// Pods are expedited only after the API reports the owned namespace as terminating, so the
    /// product's own deletion request remains the observed behavior.
    /// </remarks>
    public static async Task WaitForRequestedDeletionAsync(
        IKubernetes client,
        string name,
        string uid,
        TestRunIdentity identity,
        string location,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            var expedited = false;
            while (await ReadCurrentAsync(client, name, uid, deadline.Token) is { } current)
            {
                if (!IsOwned(current, uid, identity))
                    throw new InvalidOperationException(
                        $"Refusing to expedite namespace '{name}' {location} because its ownership labels changed.");
                if (!expedited && current.Metadata.DeletionTimestamp is not null)
                {
                    await ExpeditePodsAsync(client, name, deadline.Token);
                    expedited = true;
                }

                await Task.Delay(PollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested &&
                                                 !cancellationToken.IsCancellationRequested)
        {
            throw NotDeleted(name, location, timeout);
        }
    }

    private static async Task<V1Namespace?> ReadCurrentAsync(
        IKubernetes client,
        string name,
        string uid,
        CancellationToken cancellationToken)
    {
        try
        {
            var current = await client.CoreV1.ReadNamespaceAsync(name, cancellationToken: cancellationToken);
            return string.Equals(current.Metadata.Uid, uid, StringComparison.Ordinal) ? current : null;
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static Task ExpeditePodsAsync(
        IKubernetes client,
        string name,
        CancellationToken cancellationToken) => client.CoreV1.DeleteCollectionNamespacedPodAsync(
        name,
        new V1DeleteOptions { GracePeriodSeconds = 0 },
        gracePeriodSeconds: 0,
        cancellationToken: cancellationToken);

    private static TimeoutException NotDeleted(
        string name,
        string location,
        TimeSpan timeout) => new(
        $"Namespace '{name}' {location} was not deleted within {timeout.TotalSeconds:0} seconds.");

    private static bool IsOwned(
        V1Namespace existing,
        string uid,
        TestRunIdentity identity) => string.Equals(existing.Metadata.Uid, uid, StringComparison.Ordinal) &&
        existing.Metadata.Labels is { } labels && HasLabel(labels, TestRunIdentity.OwnerLabel, TestRunIdentity.Owner) &&
        HasLabel(labels, TestRunIdentity.WorktreeLabel, identity.WorktreeId) && HasLabel(
            labels,
            TestRunIdentity.RunLabel,
            identity.RunId);

    private static bool HasLabel(
        IDictionary<string, string> labels,
        string key,
        string expected) => labels.TryGetValue(key, out var value) &&
        string.Equals(value, expected, StringComparison.Ordinal);

    private static IDisposable? Measure(TestTimings? timings, string phase) => timings?.Measure(phase);
}
