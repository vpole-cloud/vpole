// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.ResultType;

namespace Pole.Features.ResourceGroups.Application.Kubernetes;

public sealed record RuntimeCellNamespaceOwnershipConflict(
    string KubernetesNamespace
);

/// <param name="KubernetesNamespace">The namespace that was not established.</param>
/// <param name="ClusterDidNotAnswer">The only reason is a missing answer; see <see cref="KubernetesAnswer" />.</param>
public sealed record RuntimeCellNamespaceUnavailable(
    string KubernetesNamespace,
    bool ClusterDidNotAnswer = false
);

public sealed record RuntimeCellDeploymentTargetUnavailable(
    string KubernetesNamespace,
    DeploymentTargetUnavailableReason Reason
);

public sealed record RuntimeCellNamespaceDeletionPending(
    string KubernetesNamespace
);

public sealed record RuntimeCellNetworkPolicyOwnershipConflict(
    string KubernetesNamespace
);

/// <param name="KubernetesNamespace">The namespace whose policies were not established.</param>
/// <param name="ClusterDidNotAnswer">
///     The only reason is a missing answer; see <see cref="KubernetesAnswer" />. False when a policy was already seen to
///     be missing or different.
/// </param>
public sealed record RuntimeCellNetworkPolicyUnavailable(
    string KubernetesNamespace,
    bool ClusterDidNotAnswer = false
);

public union RuntimeCellEnsureOutcome(
    Unit,
    RuntimeCellNamespaceOwnershipConflict,
    RuntimeCellNamespaceUnavailable,
    RuntimeCellDeploymentTargetUnavailable,
    RuntimeCellNetworkPolicyOwnershipConflict,
    RuntimeCellNetworkPolicyUnavailable);

public union RuntimeCellDeleteOutcome(
    Unit,
    RuntimeCellNamespaceOwnershipConflict,
    RuntimeCellNamespaceUnavailable,
    RuntimeCellNamespaceDeletionPending);

public delegate Task<RuntimeCellEnsureOutcome> EnsureRuntimeCellNamespace(
    RuntimeCell runtimeCell,
    CancellationToken cancellationToken = default);

public delegate Task<RuntimeCellDeleteOutcome> DeleteRuntimeCellNamespace(
    RuntimeCell runtimeCell,
    CancellationToken cancellationToken = default);

public sealed class KubernetesRuntimeCellNamespaceManager(
    IKubernetesClientProvider kubernetesClientProvider,
    KubernetesOptions? kubernetesOptions = null
)
{
    private const int MaximumWriteAttempts = 3;

    public async Task<RuntimeCellEnsureOutcome> EnsureCreatedAsync(
        RuntimeCell runtimeCell,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtimeCell);

        try
        {
            var kubernetes = await kubernetesClientProvider.GetAsync(runtimeCell.DeploymentTargetId, cancellationToken);
            // A namespace that was missing had no policies either.
            var policiesMissing = false;
            try
            {
                await kubernetes.CoreV1.CreateNamespaceAsync(
                    RuntimeCellNamespaceManifestBuilder.Build(
                        runtimeCell,
                        kubernetesOptions?.AdditionalNamespaceLabels),
                    cancellationToken: cancellationToken);
                policiesMissing = true;
            }
            catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.Conflict)
            {
                if (!await EnsurePodSecurityAsync(kubernetes, runtimeCell, cancellationToken))
                    return OwnershipConflict(runtimeCell.KubernetesNamespace);
            }

            // Traffic isolation comes first, so that a later failure cannot stop its repair.
            foreach (var policy in RuntimeCellNetworkPolicyManifestBuilder.Build(runtimeCell))
            {
                var outcome = await EnsureNetworkPolicyAsync(
                    kubernetes,
                    runtimeCell,
                    policy,
                    policiesMissing,
                    cancellationToken);
                if (outcome is not Unit)
                    return outcome;
            }

            await EnsureDefaultServiceAccountAsync(kubernetes, runtimeCell.KubernetesNamespace, cancellationToken);
            return Unit.Value;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DeploymentTargetUnavailableException exception)
        {
            return new RuntimeCellDeploymentTargetUnavailable(runtimeCell.KubernetesNamespace, exception.Reason);
        }
        catch (HttpOperationException exception)
        {
            return new RuntimeCellNamespaceUnavailable(
                runtimeCell.KubernetesNamespace,
                KubernetesAnswer.IsMissing(exception));
        }
    }

    /// <returns>Whether the existing namespace belongs to the cell.</returns>
    private static async Task<bool> EnsurePodSecurityAsync(
        IKubernetes kubernetes,
        RuntimeCell runtimeCell,
        CancellationToken cancellationToken)
    {
        var needsRepair = false;
        try
        {
            for (var attempt = 1;; attempt++)
            {
                var existing = await kubernetes.CoreV1.ReadNamespaceAsync(
                    runtimeCell.KubernetesNamespace,
                    cancellationToken: cancellationToken);
                if (!HasExpectedOwnership(existing, runtimeCell))
                    return false;

                var labels = existing.Metadata.Labels;
                if (labels.TryGetValue(RestrictedPodSecurity.EnforceLabel, out var level) &&
                    string.Equals(level, RestrictedPodSecurity.EnforceLevel, StringComparison.Ordinal) &&
                    !labels.ContainsKey(RestrictedPodSecurity.EnforceVersionLabel))
                    return true;

                needsRepair = true;
                try
                {
                    // The UID and version keep the patch from reaching a namespace whose ownership was not verified.
                    await kubernetes.CoreV1.PatchNamespaceAsync(
                        new V1Patch(
                            new
                            {
                                metadata = new
                                {
                                    uid = existing.Metadata.Uid,
                                    resourceVersion = existing.Metadata.ResourceVersion,
                                    // A null removes the label: an old pinned version lacks some of the current checks.
                                    labels = new Dictionary<string, string?>
                                    {
                                        [RestrictedPodSecurity.EnforceLabel] = RestrictedPodSecurity.EnforceLevel,
                                        [RestrictedPodSecurity.EnforceVersionLabel] = null,
                                    },
                                },
                            },
                            V1Patch.PatchType.MergePatch),
                        existing.Metadata.Name,
                        cancellationToken: cancellationToken);
                    return true;
                }
                catch (HttpOperationException exception) when (attempt < MaximumWriteAttempts &&
                                                               exception.Response?.StatusCode ==
                                                               HttpStatusCode.Conflict)
                {
                    // Someone else changed the namespace, for example another check of this cell. Read it again.
                }
            }
        }
        catch (Exception exception) when (needsRepair && KubernetesAnswer.MarkUnrepairedRule(exception))
        {
            // The filter only marks the exception. A caller decides about it.
            throw;
        }
    }

    /// <summary>
    ///     Operators such as SeaweedFS run pods under the default account without a setting to omit its token.
    ///     Kubernetes creates the account soon after the namespace, so either side may create it first.
    /// </summary>
    private static async Task EnsureDefaultServiceAccountAsync(
        IKubernetes kubernetes,
        string kubernetesNamespace,
        CancellationToken cancellationToken)
    {
        const string name = "default";
        try
        {
            await kubernetes.CoreV1.CreateNamespacedServiceAccountAsync(
                new V1ServiceAccount
                {
                    ApiVersion = "v1",
                    Kind = "ServiceAccount",
                    Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = kubernetesNamespace },
                    AutomountServiceAccountToken = false,
                },
                kubernetesNamespace,
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.Conflict)
        {
            await kubernetes.CoreV1.PatchNamespacedServiceAccountAsync(
                new V1Patch(
                    new V1ServiceAccount { AutomountServiceAccountToken = false },
                    V1Patch.PatchType.MergePatch),
                name,
                kubernetesNamespace,
                cancellationToken: cancellationToken);
        }
    }

    private static async Task<RuntimeCellEnsureOutcome> EnsureNetworkPolicyAsync(
        IKubernetes kubernetes,
        RuntimeCell runtimeCell,
        V1NetworkPolicy desired,
        bool needsRepair,
        CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 1;; attempt++)
                try
                {
                    return await WriteNetworkPolicyAsync(
                        kubernetes,
                        runtimeCell,
                        desired,
                        () => needsRepair = true,
                        cancellationToken);
                }
                catch (HttpOperationException exception) when (attempt < MaximumWriteAttempts &&
                                                               exception.Response?.StatusCode is HttpStatusCode.Conflict
                                                                   or HttpStatusCode.NotFound)
                {
                    // Another check of this cell wrote the policy, or it was deleted meanwhile. Read it again.
                    needsRepair |= exception.Response?.StatusCode == HttpStatusCode.NotFound;
                    desired.Metadata.ResourceVersion = null;
                }
        }
        catch (Exception exception) when (needsRepair && KubernetesAnswer.MarkUnrepairedRule(exception))
        {
            // The filter only marks the exception. The next handlers, here or in a caller, decide about it.
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpOperationException exception)
        {
            return new RuntimeCellNetworkPolicyUnavailable(
                runtimeCell.KubernetesNamespace,
                KubernetesAnswer.IsMissing(exception));
        }
    }

    private static async Task<RuntimeCellEnsureOutcome> WriteNetworkPolicyAsync(
        IKubernetes kubernetes,
        RuntimeCell runtimeCell,
        V1NetworkPolicy desired,
        Action needsRepair,
        CancellationToken cancellationToken)
    {
        try
        {
            await kubernetes.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
                desired,
                runtimeCell.KubernetesNamespace,
                cancellationToken: cancellationToken);
            return Unit.Value;
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.Conflict)
        {
            var stored = await StoredNetworkPolicy.ReadAsync(
                kubernetes,
                desired.Metadata.Name,
                runtimeCell.KubernetesNamespace,
                cancellationToken);
            var existing = stored.Policy;
            if (!HasExpectedOwnership(existing.Metadata?.Labels, runtimeCell))
                return new RuntimeCellNetworkPolicyOwnershipConflict(runtimeCell.KubernetesNamespace);
            if (stored.Matches(desired))
                return Unit.Value;

            needsRepair();
            desired.Metadata.ResourceVersion = existing.Metadata!.ResourceVersion;
            await kubernetes.NetworkingV1.ReplaceNamespacedNetworkPolicyAsync(
                desired,
                desired.Metadata.Name,
                runtimeCell.KubernetesNamespace,
                cancellationToken: cancellationToken);
            return Unit.Value;
        }
    }

    public async Task<RuntimeCellDeleteOutcome> DeleteAsync(
        RuntimeCell runtimeCell,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtimeCell);

        try
        {
            var kubernetes = await kubernetesClientProvider.GetAsync(runtimeCell.DeploymentTargetId, cancellationToken);
            V1Namespace existing;
            try
            {
                existing = await kubernetes.CoreV1.ReadNamespaceAsync(
                    runtimeCell.KubernetesNamespace,
                    cancellationToken: cancellationToken);
            }
            catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
            {
                return Unit.Value;
            }

            if (!HasExpectedOwnership(existing, runtimeCell))
                return OwnershipConflict(runtimeCell.KubernetesNamespace);

            try
            {
                await kubernetes.CoreV1.DeleteNamespaceAsync(
                    runtimeCell.KubernetesNamespace,
                    cancellationToken: cancellationToken);
            }
            catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
            {
                return Unit.Value;
            }

            try
            {
                var remaining = await kubernetes.CoreV1.ReadNamespaceAsync(
                    runtimeCell.KubernetesNamespace,
                    cancellationToken: cancellationToken);
                return HasExpectedOwnership(remaining, runtimeCell)
                    ? DeletionPending(runtimeCell.KubernetesNamespace)
                    : OwnershipConflict(runtimeCell.KubernetesNamespace);
            }
            catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
            {
                return Unit.Value;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DeploymentTargetUnavailableException)
        {
            return DeploymentTargetFailure(runtimeCell.KubernetesNamespace);
        }
        catch (HttpOperationException)
        {
            return KubernetesFailure(runtimeCell.KubernetesNamespace);
        }
    }

    private static bool HasExpectedOwnership(V1Namespace existing, RuntimeCell runtimeCell) =>
        HasExpectedOwnership(existing.Metadata?.Labels, runtimeCell);

    private static bool HasExpectedOwnership(IDictionary<string, string>? labels, RuntimeCell runtimeCell)
    {
        if (labels is null)
            return false;

        return RuntimeCellNamespaceManifestBuilder.ExpectedOwnershipLabels(runtimeCell)
            .All(expected => labels.TryGetValue(expected.Key, out var actual) &&
                string.Equals(actual, expected.Value, StringComparison.Ordinal));
    }

    private static RuntimeCellNamespaceOwnershipConflict OwnershipConflict(string namespaceName) => new(namespaceName);

    private static RuntimeCellNamespaceUnavailable KubernetesFailure(string namespaceName) => new(namespaceName);

    private static RuntimeCellNamespaceDeletionPending DeletionPending(string namespaceName) => new(namespaceName);

    private static RuntimeCellNamespaceUnavailable DeploymentTargetFailure(string namespaceName) => new(namespaceName);
}
