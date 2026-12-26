// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Kubernetes;

public sealed record ResourcePoliciesRemoved;

/// <summary>A later attempt can finish the removal.</summary>
public sealed record ResourcePoliciesRemovalPending;

/// <summary>The policies stay without rules, because the runtime cell can no longer confirm its baseline.</summary>
public sealed record ResourcePoliciesLeftClosed(
    string Reason
);

public union RemoveResourcePoliciesOutcome(
    ResourcePoliciesRemoved,
    ResourcePoliciesRemovalPending,
    ResourcePoliciesLeftClosed);

/// <summary>Removes every network policy of a deleted deployment.</summary>
public delegate Task<RemoveResourcePoliciesOutcome> RemoveResourcePolicies(
    ResourcePolicyIdentity identity,
    ResourcePlacementState cellState,
    CancellationToken cancellationToken = default);

/// <summary>
///     Removes the policies of a deleted deployment. Policies only add permissions, so a policy without rules can go
///     while pods are still stopping, as long as the baseline of the namespace denies their traffic.
/// </summary>
internal sealed class KubernetesResourcePolicyRemover(
    EnsureRuntimeCellIngressBaseline ensureRuntimeCellIngressBaseline,
    IKubernetesClientProvider kubernetesClientProvider
)
{
    private enum BaselineState
    {
        Confirmed,
        NotNow,
        NotUsable,
    }

    /// <param name="identity">The deleted deployment.</param>
    /// <param name="cellState">The state of the runtime cell when this deletion attempt started.</param>
    /// <param name="cancellationToken">Cancels the removal.</param>
    public async Task<RemoveResourcePoliciesOutcome> InvokeAsync(
        ResourcePolicyIdentity identity,
        ResourcePlacementState cellState,
        CancellationToken cancellationToken = default)
    {
        var kubernetes = await kubernetesClientProvider.GetAsync(identity.DeploymentTargetId, cancellationToken);
        var policies = await ListAsync(kubernetes, identity, cancellationToken);
        // The baseline check would create a missing namespace again, so it runs only while there is something to remove.
        if (policies.Count == 0 || await IsNamespaceGoneAsync(
                kubernetes,
                identity.KubernetesNamespace,
                cancellationToken))
            return new ResourcePoliciesRemoved();

        for (var i = 0; i < policies.Count; i++)
            if (!ResourcePolicyMetadata.IsClosed(policies[i]))
            {
                if (await CloseAsync(kubernetes, policies[i], cancellationToken) is not { } closed)
                    return new ResourcePoliciesRemovalPending();
                policies[i] = closed;
            }

        var baseline = await ensureRuntimeCellIngressBaseline(
            new EnsureRuntimeCellIngressBaselineRequest(
                TenantId: identity.TenantId,
                RuntimeCellId: identity.RuntimeCellId,
                DeploymentTargetId: identity.DeploymentTargetId,
                KubernetesNamespace: identity.KubernetesNamespace),
            cancellationToken);
        switch (Classify(baseline, cellState))
        {
            case BaselineState.NotUsable:
                return new ResourcePoliciesLeftClosed(baseline.Value!.GetType().Name);
            case BaselineState.NotNow:
                return new ResourcePoliciesRemovalPending();
        }

        foreach (var policy in policies)
            await DeleteAsync(kubernetes, policy, cancellationToken);

        return (await ListAsync(kubernetes, identity, cancellationToken)).Count == 0
            ? new ResourcePoliciesRemoved()
            : new ResourcePoliciesRemovalPending();
    }

    /// <summary>Deletes exactly this version of the policy. A changed or missing policy is left alone.</summary>
    internal static async Task DeleteAsync(
        IKubernetes kubernetes,
        V1NetworkPolicy policy,
        CancellationToken cancellationToken)
    {
        try
        {
            await kubernetes.NetworkingV1.DeleteNamespacedNetworkPolicyAsync(
                policy.Metadata.Name,
                policy.Metadata.NamespaceProperty,
                new V1DeleteOptions
                {
                    Preconditions = new V1Preconditions
                    {
                        Uid = policy.Metadata.Uid,
                        ResourceVersion = policy.Metadata.ResourceVersion,
                    },
                },
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode is HttpStatusCode.Conflict
                                                           or HttpStatusCode.NotFound)
        {
        }
    }

    // Both switches list every case, so that a new one fails the build instead of joining a group.
#pragma warning disable CS8524 // An unnamed enum value cannot occur.
    private static BaselineState Classify(
        EnsureRuntimeCellIngressBaselineOutcome baseline,
        ResourcePlacementState cellState) => baseline switch
    {
        null => throw new InvalidOperationException("The ingress baseline returned no outcome."),
        RuntimeCellIngressBaselineReady => BaselineState.Confirmed,
        RuntimeCellIngressBaselineNotReady => cellState switch
        {
            // A cell may never recover, and its group could not be deleted while this deletion waits.
            ResourcePlacementState.Failed or ResourcePlacementState.Deleting or ResourcePlacementState.Deleted =>
                BaselineState.NotUsable,
            ResourcePlacementState.Provisioning or ResourcePlacementState.Ready => BaselineState.NotNow,
        },
        RuntimeCellIngressBaselineNamespaceOwnershipConflict or RuntimeCellIngressBaselinePolicyOwnershipConflict =>
            BaselineState.NotUsable,
        // A lasting refusal ends here too: repeated failed checks mark the cell as failed.
        RuntimeCellIngressBaselineNamespaceUnavailable or RuntimeCellIngressBaselinePolicyUnavailable
            or RuntimeCellIngressBaselinePlacementMismatch or RuntimeCellIngressBaselineTargetNotFound
            or RuntimeCellIngressBaselineTargetDisabled or RuntimeCellIngressBaselineDefaultTargetNotConfigured
            or RuntimeCellIngressBaselineTargetConnectionUnavailable => BaselineState.NotNow,
    };
#pragma warning restore CS8524

    private static async Task<List<V1NetworkPolicy>> ListAsync(
        IKubernetes kubernetes,
        ResourcePolicyIdentity identity,
        CancellationToken cancellationToken)
    {
        var policies = await kubernetes.NetworkingV1.ListNamespacedNetworkPolicyAsync(
            identity.KubernetesNamespace,
            labelSelector: ResourcePolicyMetadata.Selector(identity),
            cancellationToken: cancellationToken);
        return policies.Items.Where(policy => ResourcePolicyMetadata.HasOwnName(policy, identity)).ToList();
    }

    private static async Task<bool> IsNamespaceGoneAsync(
        IKubernetes kubernetes,
        string name,
        CancellationToken cancellationToken)
    {
        try
        {
            var existing = await kubernetes.CoreV1.ReadNamespaceAsync(name, cancellationToken: cancellationToken);
            return existing.Metadata.DeletionTimestamp is not null;
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            return true;
        }
    }

    /// <returns>The closed policy, or null when someone else changed or removed it.</returns>
    private static async Task<V1NetworkPolicy?> CloseAsync(
        IKubernetes kubernetes,
        V1NetworkPolicy policy,
        CancellationToken cancellationToken)
    {
        try
        {
            return await kubernetes.NetworkingV1.ReplaceNamespacedNetworkPolicyAsync(
                ResourcePolicyMetadata.Closed(policy),
                policy.Metadata.Name,
                policy.Metadata.NamespaceProperty,
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode is HttpStatusCode.Conflict
                                                           or HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
