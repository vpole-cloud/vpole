// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Recovery;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceGroups.Contracts;

namespace Pole.Features.ResourceConnections.Application.Kubernetes;

public sealed record ResourceConnectionPolicySucceeded;

public sealed record ResourceConnectionPolicyDesiredStateChanged;

public sealed record ResourceConnectionPolicyTargetUnavailable;

public sealed record ResourceConnectionPolicyBaselineUnavailable;

public sealed record ResourceConnectionPolicyNamespaceUnavailable;

public sealed record ResourceConnectionPolicyOwnershipConflict;

public sealed record ResourceConnectionPolicyConcurrentWrite;

public sealed record ResourceConnectionPolicyRequestRejected;

public sealed record ResourceConnectionPolicyTransportUnavailable;

public union ResourceConnectionPolicyApplyOutcome(
    ResourceConnectionPolicySucceeded,
    ResourceConnectionPolicyDesiredStateChanged,
    ResourceConnectionPolicyTargetUnavailable,
    ResourceConnectionPolicyBaselineUnavailable,
    ResourceConnectionPolicyNamespaceUnavailable,
    ResourceConnectionPolicyOwnershipConflict,
    ResourceConnectionPolicyConcurrentWrite,
    ResourceConnectionPolicyRequestRejected,
    ResourceConnectionPolicyTransportUnavailable);

public union ResourceConnectionPolicyDeleteOutcome(
    ResourceConnectionPolicySucceeded,
    ResourceConnectionPolicyDesiredStateChanged,
    ResourceConnectionPolicyTargetUnavailable,
    ResourceConnectionPolicyOwnershipConflict,
    ResourceConnectionPolicyConcurrentWrite,
    ResourceConnectionPolicyRequestRejected,
    ResourceConnectionPolicyTransportUnavailable);

public interface IResourceConnectionPolicyTarget
{
    Task<ResourceConnectionPolicyApplyOutcome> ApplyAsync(
        ResourceConnection connection,
        ConnectionTargetSnapshot snapshot,
        CancellationToken cancellationToken = default);

    Task<ResourceConnectionPolicyDeleteOutcome> DeleteAsync(
        ResourceConnection connection,
        ConnectionTargetSnapshot snapshot,
        CancellationToken cancellationToken = default);

    Task<ResourceConnectionPolicyDeleteOutcome> DeleteTombstoneAsync(
        ResourceConnectionCleanupTombstone tombstone,
        ConnectionTargetSnapshot snapshot,
        CancellationToken cancellationToken = default);
}

internal sealed class KubernetesResourceConnectionPolicyTarget(
    IKubernetesClientProvider clients,
    EnsureRuntimeCellIngressBaseline ensureBaseline,
    LoadResourceConnection loadConnection,
    LoadResourceConnectionTombstone loadTombstone
) : IResourceConnectionPolicyTarget
{
    public async Task<ResourceConnectionPolicyApplyOutcome> ApplyAsync(
        ResourceConnection connection,
        ConnectionTargetSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        // The first failure is reported. It stops granting access, but not closing the access that is no longer wanted.
        ResourceConnectionPolicyApplyOutcome? failure = null;
        try
        {
            var baseline = await ensureBaseline(
                new EnsureRuntimeCellIngressBaselineRequest(
                    TenantId: connection.TenantId,
                    RuntimeCellId: snapshot.DestinationRuntimeCellId,
                    DeploymentTargetId: snapshot.TargetId,
                    KubernetesNamespace: snapshot.DestinationNamespace),
                cancellationToken: cancellationToken);
            failure = BaselineFailure(baseline);
            if (failure?.Value is ResourceConnectionPolicyTargetUnavailable)
                return failure.Value;

            var client = await clients.GetAsync(snapshot.TargetId, cancellationToken);
            // Ingress opens last, so a connection is usable only when both ends are in place.
            var opened = ImmutableList<ConnectionSourcePlacement>.Empty;
            if (failure is null)
                foreach (var source in snapshot.Sources)
                {
                    var egress = await TryApplyAsync(() => WriteEgressAsync(
                        client,
                        connection,
                        snapshot,
                        source,
                        cancellationToken));
                    if (egress is null)
                        opened = opened.Add(source);
                    else if (egress.Value.Value is ResourceConnectionPolicyDesiredStateChanged)
                        return egress.Value;
                    failure ??= egress;
                }

            var ingress = await TryApplyAsync(() => WriteIngressAsync(
                client,
                connection,
                snapshot,
                opened,
                cancellationToken));
            if (ingress?.Value is ResourceConnectionPolicyDesiredStateChanged)
                return ingress.Value;
            failure ??= ingress;

            var stale = await TryApplyAsync(() => DeleteStaleEgressAsync(
                client,
                connection,
                snapshot,
                opened,
                cancellationToken));
            if (stale?.Value is ResourceConnectionPolicyDesiredStateChanged)
                return stale.Value;
            return failure ?? stale ?? new ResourceConnectionPolicySucceeded();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DeploymentTargetUnavailableException)
        {
            return failure ?? new ResourceConnectionPolicyTargetUnavailable();
        }
        catch (HttpOperationException exception)
        {
            return failure ?? ApplyFailureForHttp(exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutException ||
                                          exception is OperationCanceledException)
        {
            // The remaining calls would only wait for the same server, so the revocation waits for the next attempt.
            return failure ?? new ResourceConnectionPolicyTransportUnavailable();
        }
    }

    public Task<ResourceConnectionPolicyDeleteOutcome> DeleteAsync(
        ResourceConnection connection,
        ConnectionTargetSnapshot snapshot,
        CancellationToken cancellationToken = default) => DeletePolicyAsync(
        connection.TenantId,
        connection.Id,
        snapshot,
        ct => IsCurrentCleanupAsync(connection, snapshot, ct),
        cancellationToken);

    public Task<ResourceConnectionPolicyDeleteOutcome> DeleteTombstoneAsync(
        ResourceConnectionCleanupTombstone tombstone,
        ConnectionTargetSnapshot snapshot,
        CancellationToken cancellationToken = default) => DeletePolicyAsync(
        tombstone.TenantId,
        tombstone.Id,
        snapshot,
        ct => IsCurrentTombstoneAsync(tombstone, snapshot, ct),
        cancellationToken);

    private async Task<ResourceConnectionPolicyDeleteOutcome> DeletePolicyAsync(
        string tenantId,
        string connectionId,
        ConnectionTargetSnapshot snapshot,
        Func<CancellationToken, Task<bool>> isAuthorized,
        CancellationToken cancellationToken)
    {
        // The first failure is reported, but the other policies are still removed: either end closes the connection.
        ResourceConnectionPolicyDeleteOutcome? failure = null;
        try
        {
            var client = await clients.GetAsync(snapshot.TargetId, cancellationToken);
            var policies = ImmutableList<V1NetworkPolicy>.Empty;
            failure = await TryDeleteAsync(async () =>
            {
                var ingress = await ReadAsync(
                    client,
                    ResourceConnectionPolicyManifestBuilder.PolicyName(connectionId),
                    snapshot.DestinationNamespace,
                    cancellationToken);
                if (ingress is null)
                    return null;
                if (!ResourceConnectionPolicyManifestBuilder.IsOwned(
                        ingress,
                        tenantId,
                        connectionId,
                        snapshot.PolicyLocation))
                    return new ResourceConnectionPolicyOwnershipConflict();
                policies = policies.Add(ingress);
                return null;
            });
            var listFailure = await TryDeleteAsync(async () =>
            {
                policies = policies.AddRange(
                    await ListEgressAsync(
                        client,
                        tenantId,
                        connectionId,
                        snapshot.PolicyLocation,
                        cancellationToken));
                return null;
            });
            failure ??= listFailure;

            foreach (var policy in policies)
            {
                if (!await isAuthorized(cancellationToken))
                    return new ResourceConnectionPolicyDesiredStateChanged();
                var deletion = await TryDeleteAsync(async () =>
                {
                    await DeleteExactAsync(client, policy, cancellationToken);
                    return null;
                });
                failure ??= deletion;
            }

            return failure ?? new ResourceConnectionPolicySucceeded();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DeploymentTargetUnavailableException)
        {
            return failure ?? new ResourceConnectionPolicyTargetUnavailable();
        }
        catch (HttpOperationException exception)
        {
            return failure ?? DeleteFailureForHttp(exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutException ||
                                          exception is OperationCanceledException)
        {
            return failure ?? new ResourceConnectionPolicyTransportUnavailable();
        }
    }

    // Kubernetes answered with an error. Transport errors and timeouts pass through and stop the attempt.
    private static async Task<ResourceConnectionPolicyApplyOutcome?> TryApplyAsync(
        Func<Task<ResourceConnectionPolicyApplyOutcome?>> step)
    {
        try
        {
            return await step();
        }
        catch (HttpOperationException exception)
        {
            return ApplyFailureForHttp(exception);
        }
    }

    private static async Task<ResourceConnectionPolicyDeleteOutcome?> TryDeleteAsync(
        Func<Task<ResourceConnectionPolicyDeleteOutcome?>> step)
    {
        try
        {
            return await step();
        }
        catch (HttpOperationException exception)
        {
            return DeleteFailureForHttp(exception);
        }
    }

    private async Task<ResourceConnectionPolicyApplyOutcome?> WriteEgressAsync(
        IKubernetes client,
        ResourceConnection connection,
        ConnectionTargetSnapshot snapshot,
        ConnectionSourcePlacement source,
        CancellationToken cancellationToken)
    {
        var desired = ResourceConnectionPolicyManifestBuilder.BuildEgress(connection, snapshot, source);
        var existing = await ReadAsync(
            client,
            desired.Metadata.Name,
            desired.Metadata.NamespaceProperty,
            cancellationToken);
        if (existing is not null &&
            !ResourceConnectionPolicyManifestBuilder.IsOwnedEgress(existing, connection.TenantId, connection.Id))
            return new ResourceConnectionPolicyOwnershipConflict();
        return await WriteAsync(
            client,
            existing,
            desired,
            ct => IsCurrentApplyAsync(connection, snapshot, ct),
            cancellationToken);
    }

    /// <summary>
    ///     Allows the sources whose egress is open. Another current source keeps what the existing policy already gives it
    ///     on the same port, but is never added.
    /// </summary>
    private async Task<ResourceConnectionPolicyApplyOutcome?> WriteIngressAsync(
        IKubernetes client,
        ResourceConnection connection,
        ConnectionTargetSnapshot snapshot,
        ImmutableList<ConnectionSourcePlacement> opened,
        CancellationToken cancellationToken)
    {
        var existing = await ReadAsync(
            client,
            ResourceConnectionPolicyManifestBuilder.PolicyName(connection.Id),
            snapshot.DestinationNamespace,
            cancellationToken);
        if (existing is not null && !ResourceConnectionPolicyManifestBuilder.IsOwned(
                existing,
                connection.TenantId,
                connection.Id,
                snapshot.PolicyLocation))
            return new ResourceConnectionPolicyOwnershipConflict();

        var allowed = snapshot.Sources.FindAll(source => opened.Contains(source) || (existing is not null &&
            ResourceConnectionPolicyManifestBuilder.AlreadyAllows(
                existing,
                ResourceConnectionPolicyManifestBuilder.Build(connection, snapshot with { Sources = [source] }))));
        if (!allowed.IsEmpty)
            return await WriteAsync(
                client,
                existing,
                ResourceConnectionPolicyManifestBuilder.Build(connection, snapshot with { Sources = allowed }),
                ct => IsCurrentApplyAsync(connection, snapshot, ct),
                cancellationToken);
        if (existing is null)
            return null;
        if (!await IsCurrentApplyAsync(connection, snapshot, cancellationToken))
            return new ResourceConnectionPolicyDesiredStateChanged();
        await DeleteExactAsync(client, existing, cancellationToken);
        return null;
    }

    /// <summary>
    ///     Deletes the egress policies of removed sources, and those that still open an old port or destination because
    ///     their new version could not be written.
    /// </summary>
    private async Task<ResourceConnectionPolicyApplyOutcome?> DeleteStaleEgressAsync(
        IKubernetes client,
        ResourceConnection connection,
        ConnectionTargetSnapshot snapshot,
        ImmutableList<ConnectionSourcePlacement> opened,
        CancellationToken cancellationToken)
    {
        var existing = await ListEgressAsync(
            client,
            connection.TenantId,
            connection.Id,
            snapshot.PolicyLocation,
            cancellationToken);
        var stale = existing.RemoveAll(policy => snapshot.Sources.Any(source =>
        {
            var desired = ResourceConnectionPolicyManifestBuilder.BuildEgress(connection, snapshot, source);
            return policy.Metadata.Name == desired.Metadata.Name &&
                policy.Metadata.NamespaceProperty == desired.Metadata.NamespaceProperty &&
                (opened.Contains(source) || ResourceConnectionPolicyManifestBuilder.AlreadyAllows(policy, desired));
        }));

        ResourceConnectionPolicyApplyOutcome? failure = null;
        foreach (var policy in stale)
        {
            if (!await IsCurrentApplyAsync(connection, snapshot, cancellationToken))
                return new ResourceConnectionPolicyDesiredStateChanged();
            var deletion = await TryApplyAsync(async () =>
            {
                await DeleteExactAsync(client, policy, cancellationToken);
                return null;
            });
            failure ??= deletion;
        }

        return failure;
    }

    private static async Task<ResourceConnectionPolicyApplyOutcome?> WriteAsync(
        IKubernetes client,
        V1NetworkPolicy? existing,
        V1NetworkPolicy desired,
        Func<CancellationToken, Task<bool>> isCurrent,
        CancellationToken cancellationToken)
    {
        // The read and baseline call can take time. Check the Mongo authority
        // immediately before a cluster write; a later change is repaired by
        // its own outbox request and the periodic recovery scan.
        if (!await isCurrent(cancellationToken))
            return new ResourceConnectionPolicyDesiredStateChanged();
        if (existing is not null && ResourceConnectionPolicyManifestBuilder.MatchesDesired(existing, desired))
            return null;

        V1NetworkPolicy written;
        if (existing is null)
        {
            written = await client.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
                desired,
                desired.Metadata.NamespaceProperty,
                cancellationToken: cancellationToken);
        }
        else
        {
            desired.Metadata.ResourceVersion = existing.Metadata.ResourceVersion;
            written = await client.NetworkingV1.ReplaceNamespacedNetworkPolicyAsync(
                desired,
                desired.Metadata.Name,
                desired.Metadata.NamespaceProperty,
                cancellationToken: cancellationToken);
        }

        if (await isCurrent(cancellationToken))
            return null;

        // A stale create can complete after a newer delete saw 404. The
        // preconditions remove only this exact write, never a replacement
        // from a newer generation. The durable tombstone also retries it.
        if (string.IsNullOrWhiteSpace(written.Metadata?.Uid) ||
            string.IsNullOrWhiteSpace(written.Metadata.ResourceVersion))
            return new ResourceConnectionPolicyRequestRejected();
        await DeleteExactAsync(client, written, cancellationToken);
        return new ResourceConnectionPolicyDesiredStateChanged();
    }

    private static async Task<ImmutableList<V1NetworkPolicy>> ListEgressAsync(
        IKubernetes client,
        string tenantId,
        string connectionId,
        ConnectionPolicyLocation location,
        CancellationToken cancellationToken)
    {
        // Earlier sources are not stored, so their policies can only be found by label.
        var policies = await client.NetworkingV1.ListNetworkPolicyForAllNamespacesAsync(
            labelSelector: ResourceConnectionPolicyManifestBuilder.EgressSelector(connectionId, location),
            cancellationToken: cancellationToken);
        return
        [
            .. policies.Items.Where(policy =>
                ResourceConnectionPolicyManifestBuilder.IsOwnedEgress(policy, tenantId, connectionId)),
        ];
    }

    private static async Task DeleteExactAsync(
        IKubernetes client,
        V1NetworkPolicy policy,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.NetworkingV1.DeleteNamespacedNetworkPolicyAsync(
                policy.Metadata.Name,
                policy.Metadata.NamespaceProperty,
                body: new V1DeleteOptions
                {
                    Preconditions = new V1Preconditions
                    {
                        Uid = policy.Metadata.Uid,
                        ResourceVersion = policy.Metadata.ResourceVersion,
                    },
                },
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            // Another cleanup already removed this exact object.
        }
    }

    private async Task<bool> IsCurrentApplyAsync(
        ResourceConnection expected,
        ConnectionTargetSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var current = await loadConnection(expected.TenantId, expected.Id, cancellationToken);
        return current?.Generation == expected.Generation && current.Lifecycle is ActiveResourceConnection active &&
            active.Targets.Any(target => target.Snapshot.HasSameResolvedValues(snapshot));
    }

    private async Task<bool> IsCurrentCleanupAsync(
        ResourceConnection expected,
        ConnectionTargetSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var current = await loadConnection(expected.TenantId, expected.Id, cancellationToken);
        if (current?.Generation != expected.Generation)
            return false;
        return current.Lifecycle switch
        {
            ActiveResourceConnection active => !active.Targets.Any(target =>
                    target.Snapshot.PolicyLocation == snapshot.PolicyLocation) &&
                active.RetiringTargets.Any(target => target.Snapshot.PolicyLocation == snapshot.PolicyLocation),
            DeletingResourceConnection deleting => deleting.Targets.Any(target =>
                target.Snapshot.PolicyLocation == snapshot.PolicyLocation),
        };
    }

    private async Task<bool> IsCurrentTombstoneAsync(
        ResourceConnectionCleanupTombstone expected,
        ConnectionTargetSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var current = await loadTombstone(expected.TenantId, expected.Id, cancellationToken);
        return current?.Generation == expected.Generation &&
            current.Targets.Any(target => target.HasSameResolvedValues(snapshot));
    }

    private static async Task<V1NetworkPolicy?> ReadAsync(
        IKubernetes client,
        string name,
        string namespaceName,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.NetworkingV1.ReadNamespacedNetworkPolicyAsync(
                name,
                namespaceName,
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static ResourceConnectionPolicyApplyOutcome ApplyFailureForHttp(HttpOperationException exception) =>
        exception.Response?.StatusCode switch
        {
            HttpStatusCode.NotFound => new ResourceConnectionPolicyNamespaceUnavailable(),
            HttpStatusCode.Conflict => new ResourceConnectionPolicyConcurrentWrite(),
            _ => new ResourceConnectionPolicyRequestRejected(),
        };

    private static ResourceConnectionPolicyApplyOutcome? BaselineFailure(
        EnsureRuntimeCellIngressBaselineOutcome outcome) => outcome switch
    {
        RuntimeCellIngressBaselineReady => null,
        RuntimeCellIngressBaselineTargetNotFound or RuntimeCellIngressBaselineTargetDisabled
            or RuntimeCellIngressBaselineDefaultTargetNotConfigured
            or RuntimeCellIngressBaselineTargetConnectionUnavailable => new ResourceConnectionPolicyTargetUnavailable(),
        RuntimeCellIngressBaselineNotReady or RuntimeCellIngressBaselinePlacementMismatch
            or RuntimeCellIngressBaselineNamespaceOwnershipConflict or RuntimeCellIngressBaselineNamespaceUnavailable
            or RuntimeCellIngressBaselinePolicyOwnershipConflict
            or RuntimeCellIngressBaselinePolicyUnavailable => new ResourceConnectionPolicyBaselineUnavailable(),
    };

    // A policy that is already gone is handled where it is read or deleted, so any other 404 proves nothing.
    private static ResourceConnectionPolicyDeleteOutcome DeleteFailureForHttp(HttpOperationException exception) =>
        exception.Response?.StatusCode switch
        {
            HttpStatusCode.Conflict => new ResourceConnectionPolicyConcurrentWrite(),
            _ => new ResourceConnectionPolicyRequestRejected(),
        };
}
