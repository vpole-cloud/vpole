// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Placements;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Kubernetes;

internal enum ResourcePolicyWriteOutcome
{
    Applied,
    StaleRevision,
    PlacementMismatch,
    OwnershipConflict,
    Unavailable,

    /// <summary>The cluster did not answer, and no difference of the policy was seen before that.</summary>
    NoAnswer,
}

/// <param name="Policy">The policy to write, carrying the target revision that it was resolved from.</param>
/// <param name="AllowsTraffic">Whether the policy opens anything; a closed policy needs no ready cell.</param>
/// <param name="CreatesClosed">Whether a missing policy is created although it opens nothing.</param>
internal sealed record ResolvedResourcePolicy(
    V1NetworkPolicy Policy,
    bool AllowsTraffic,
    bool CreatesClosed = true
);

/// <summary>
///     Writes one policy of a resource deployment, unless it is already correct. The deployment generation and the
///     target configuration revision fence every write, so a late reconciliation never restores an older policy.
///     A create has no stored version that could reject it. A new policy is therefore created without rules, and its
///     rules follow in a second write, after the deployment was checked again.
/// </summary>
internal sealed class KubernetesResourcePolicyWriter(
    LoadPolicyDeployment loadDeployment,
    LookupDeploymentTarget lookupDeploymentTarget,
    EnsureRuntimeCellIngressBaseline ensureRuntimeCellIngressBaseline,
    IKubernetesClientProvider kubernetesClientProvider
)
{
    private const int MaximumWriteAttempts = 3;

    /// <param name="identity">The deployment that owns the policy.</param>
    /// <param name="closing">The policy is being closed, which stays allowed while the deployment is deleted.</param>
    /// <param name="resolve">Builds the policy from the current deployment and target.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    public async Task<ResourcePolicyWriteOutcome> InvokeAsync(
        ResourcePolicyIdentity identity,
        bool closing,
        Func<ResourceDeployment, DeploymentTargetLookupDto, ResolvedResourcePolicy> resolve,
        CancellationToken cancellationToken)
    {
        var deployment = await loadDeployment(identity, cancellationToken);
        if (deployment is null || !IsCurrent(deployment, identity, closing))
            return ResourcePolicyWriteOutcome.StaleRevision;

        if (!IsPlaced(deployment, identity))
            return ResourcePolicyWriteOutcome.PlacementMismatch;

        var targetOutcome = await lookupDeploymentTarget(identity.DeploymentTargetId, cancellationToken);
        if (targetOutcome is not DeploymentTargetLookupDto target)
            return ResourcePolicyWriteOutcome.Unavailable;

        var targetRevision = target.WorkloadConfiguration.Revision;
        if (identity.TargetWorkloadConfigurationRevision > targetRevision)
            return ResourcePolicyWriteOutcome.StaleRevision;

        var (desired, allowTraffic, createsClosed) = resolve(deployment, target);
        var mayBeMissing = closing || (!allowTraffic && !createsClosed);
        if (allowTraffic)
        {
            if (!target.NetworkPolicy.AllowsWorkloads)
                return ResourcePolicyWriteOutcome.Unavailable;

            var baseline = await ensureRuntimeCellIngressBaseline(
                new EnsureRuntimeCellIngressBaselineRequest(
                    TenantId: identity.TenantId,
                    RuntimeCellId: identity.RuntimeCellId,
                    DeploymentTargetId: identity.DeploymentTargetId,
                    KubernetesNamespace: identity.KubernetesNamespace),
                cancellationToken: cancellationToken);
            ResourcePolicyWriteOutcome? baselineFailure = baseline switch
            {
                null => throw new InvalidOperationException("The ingress baseline returned no outcome."),
                RuntimeCellIngressBaselineReady => null,
                RuntimeCellIngressBaselinePlacementMismatch => ResourcePolicyWriteOutcome.PlacementMismatch,
                RuntimeCellIngressBaselineNotReady { ClusterDidNotAnswer: true }
                    or RuntimeCellIngressBaselineNamespaceUnavailable { ClusterDidNotAnswer: true }
                    or RuntimeCellIngressBaselinePolicyUnavailable { ClusterDidNotAnswer: true } =>
                    ResourcePolicyWriteOutcome.NoAnswer,
                RuntimeCellIngressBaselineNotReady or RuntimeCellIngressBaselineNamespaceOwnershipConflict
                    or RuntimeCellIngressBaselineNamespaceUnavailable
                    or RuntimeCellIngressBaselinePolicyOwnershipConflict or RuntimeCellIngressBaselinePolicyUnavailable
                    or RuntimeCellIngressBaselineTargetNotFound or RuntimeCellIngressBaselineTargetDisabled
                    or RuntimeCellIngressBaselineDefaultTargetNotConfigured
                    or RuntimeCellIngressBaselineTargetConnectionUnavailable => ResourcePolicyWriteOutcome.Unavailable,
            };
            if (baselineFailure is { } failure)
                return failure;
        }

        // Once the policy was seen to be missing or different, a lost connection does not excuse that.
        var needsRepair = false;
        try
        {
            var kubernetes = await kubernetesClientProvider.GetAsync(identity.DeploymentTargetId, cancellationToken);
            for (var attempt = 0; attempt < MaximumWriteAttempts; attempt++)
            {
                if (!await StillCurrentAsync(identity, closing, targetRevision, allowTraffic, cancellationToken))
                    return ResourcePolicyWriteOutcome.StaleRevision;

                desired.Metadata.ResourceVersion = null;
                // A missing policy already allows nothing, so closing it needs no create.
                var created = mayBeMissing ? null : await TryCreateClosedAsync(kubernetes, desired, cancellationToken);
                if (created is not null)
                {
                    needsRepair = true;
                    if (!await StillCurrentAsync(identity, closing, targetRevision, allowTraffic, cancellationToken))
                    {
                        await RemoveIfDeletedAsync(kubernetes, identity, created, cancellationToken);
                        return ResourcePolicyWriteOutcome.StaleRevision;
                    }

                    if (ResourcePolicyMetadata.IsClosed(desired))
                        return ResourcePolicyWriteOutcome.Applied;
                    desired.Metadata.ResourceVersion = created.Metadata.ResourceVersion;
                }
                else
                {
                    StoredNetworkPolicy stored;
                    try
                    {
                        stored = await StoredNetworkPolicy.ReadAsync(
                            kubernetes,
                            desired.Metadata.Name,
                            identity.KubernetesNamespace,
                            cancellationToken);
                    }
                    catch (HttpOperationException exception) when (exception.Response?.StatusCode ==
                                                                   HttpStatusCode.NotFound)
                    {
                        if (mayBeMissing)
                            return ResourcePolicyWriteOutcome.Applied;
                        needsRepair = true;
                        continue;
                    }

                    var existing = stored.Policy;
                    if (!HasLabels(existing, desired.Metadata.Labels))
                        return ResourcePolicyWriteOutcome.OwnershipConflict;
                    if (!CanReplace(existing, identity.DeploymentDesiredGeneration, targetRevision))
                        return ResourcePolicyWriteOutcome.StaleRevision;

                    desired.Metadata.ResourceVersion = existing.Metadata!.ResourceVersion;
                    if (!await StillCurrentAsync(identity, closing, targetRevision, allowTraffic, cancellationToken))
                        return ResourcePolicyWriteOutcome.StaleRevision;
                    if (stored.Matches(desired))
                        return ResourcePolicyWriteOutcome.Applied;
                    needsRepair = true;
                }

                try
                {
                    await kubernetes.NetworkingV1.ReplaceNamespacedNetworkPolicyAsync(
                        desired,
                        desired.Metadata.Name,
                        identity.KubernetesNamespace,
                        cancellationToken: cancellationToken);
                    return ResourcePolicyWriteOutcome.Applied;
                }
                catch (HttpOperationException exception) when (exception.Response?.StatusCode is HttpStatusCode.Conflict
                                                                   or HttpStatusCode.NotFound)
                {
                    // Someone else changed or removed the policy. Check the deployment and read it again.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DeploymentTargetUnavailableException)
        {
            return ResourcePolicyWriteOutcome.Unavailable;
        }
        catch (Exception exception) when (exception is HttpOperationException or HttpRequestException or JsonException
                                              or OperationCanceledException)
        {
            return !needsRepair && KubernetesAnswer.IsMissing(exception)
                ? ResourcePolicyWriteOutcome.NoAnswer
                : ResourcePolicyWriteOutcome.Unavailable;
        }

        return ResourcePolicyWriteOutcome.Unavailable;
    }

    /// <returns>The new policy, or null when the name is taken.</returns>
    private static async Task<V1NetworkPolicy?> TryCreateClosedAsync(
        IKubernetes kubernetes,
        V1NetworkPolicy desired,
        CancellationToken cancellationToken)
    {
        try
        {
            return await kubernetes.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
                ResourcePolicyMetadata.Closed(desired),
                desired.Metadata.NamespaceProperty,
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.Conflict)
        {
            return null;
        }
    }

    /// <summary>
    ///     Removes a policy that was created too late: the deletion may have looked for policies before it existed.
    ///     While the deployment is still wanted, a newer reconciliation uses the closed policy.
    /// </summary>
    private async Task RemoveIfDeletedAsync(
        IKubernetes kubernetes,
        ResourcePolicyIdentity identity,
        V1NetworkPolicy created,
        CancellationToken cancellationToken)
    {
        if (await loadDeployment(identity, cancellationToken) is
            {
                DesiredOperation: not ResourceDeploymentOperation.Delete, State: not DeletedResourceDeploymentState
            })
            return;

        await KubernetesResourcePolicyRemover.DeleteAsync(kubernetes, created, cancellationToken);
    }

    private async Task<bool> StillCurrentAsync(
        ResourcePolicyIdentity identity,
        bool closing,
        long targetRevision,
        bool allowTraffic,
        CancellationToken cancellationToken)
    {
        var deployment = await loadDeployment(identity, cancellationToken);
        if (deployment is null || !IsCurrent(deployment, identity, closing) || !IsPlaced(deployment, identity))
            return false;

        var targetOutcome = await lookupDeploymentTarget(identity.DeploymentTargetId, cancellationToken);
        return targetOutcome is DeploymentTargetLookupDto target &&
            target.WorkloadConfiguration.Revision == targetRevision &&
            (!allowTraffic || target.NetworkPolicy.AllowsWorkloads);
    }

    private static bool IsCurrent(
        ResourceDeployment deployment,
        ResourcePolicyIdentity identity,
        bool closing) => deployment.DesiredGeneration == identity.DeploymentDesiredGeneration &&
        deployment.State is not DeletedResourceDeploymentState &&
        (closing || deployment.DesiredOperation != ResourceDeploymentOperation.Delete);

    private static bool IsPlaced(ResourceDeployment deployment, ResourcePolicyIdentity identity) =>
        deployment.RuntimeCellId == identity.RuntimeCellId &&
        deployment.ResolvedPlacement.DeploymentTargetId == identity.DeploymentTargetId &&
        deployment.ResolvedPlacement.KubernetesNamespace == identity.KubernetesNamespace;

    private static bool HasLabels(V1NetworkPolicy existing, IDictionary<string, string> ownership) =>
        existing.Metadata?.Labels is { } labels && ownership.All(expected =>
            labels.TryGetValue(expected.Key, out var value) && string.Equals(
                value,
                expected.Value,
                StringComparison.Ordinal));

    private static bool CanReplace(
        V1NetworkPolicy existing,
        long desiredGeneration,
        long desiredTargetRevision)
    {
        var annotations = existing.Metadata?.Annotations;
        if (annotations is null ||
            !annotations.TryGetValue(PoleMetadataKeys.DeploymentGeneration, out var generationValue) ||
            !annotations.TryGetValue(
                ResourcePolicyMetadata.TargetConfigurationRevisionAnnotation,
                out var targetRevisionValue) ||
            !long.TryParse(generationValue, NumberStyles.None, CultureInfo.InvariantCulture, out var generation) ||
            !long.TryParse(
                targetRevisionValue,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var targetRevision))
            return false;

        return generation <= desiredGeneration && targetRevision <= desiredTargetRevision;
    }
}
