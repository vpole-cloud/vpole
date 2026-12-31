// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceGroups.Application.RuntimeCells;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.ResultType;

namespace Pole.Features.ResourceGroups.Application.Kubernetes;

internal sealed class KubernetesEnsureRuntimeCellIngressBaseline(
    RuntimeCellLifecyclePersistence persistence,
    EnsureRuntimeCellNamespace ensureNamespace
)
{
    public async Task<EnsureRuntimeCellIngressBaselineOutcome> InvokeAsync(
        string tenantId,
        string runtimeCellId,
        string deploymentTargetId,
        string kubernetesNamespace,
        CancellationToken cancellationToken = default)
    {
        var cell = await persistence.LoadAsync(tenantId, runtimeCellId, cancellationToken);
        if (cell is null || cell.DeploymentTargetId != deploymentTargetId ||
            cell.KubernetesNamespace != kubernetesNamespace)
            return new RuntimeCellIngressBaselinePlacementMismatch(runtimeCellId);

        if (!cell.ServesObservedGeneration)
            return new RuntimeCellIngressBaselineNotReady(runtimeCellId, cell.FailedOnlyWithoutAnswer);

        var result = await ensureNamespace(cell, cancellationToken);
        return result switch
        {
            Unit => new RuntimeCellIngressBaselineReady(),
            RuntimeCellNamespaceOwnershipConflict => new RuntimeCellIngressBaselineNamespaceOwnershipConflict(
                runtimeCellId),
            RuntimeCellNamespaceUnavailable failure => new RuntimeCellIngressBaselineNamespaceUnavailable(
                runtimeCellId,
                failure.ClusterDidNotAnswer),
            RuntimeCellDeploymentTargetUnavailable targetUnavailable => targetUnavailable.Reason switch
            {
                DeploymentTargetUnavailableReason.NotFound => new RuntimeCellIngressBaselineTargetNotFound(
                    runtimeCellId),
                DeploymentTargetUnavailableReason.Disabled => new RuntimeCellIngressBaselineTargetDisabled(
                    runtimeCellId),
                DeploymentTargetUnavailableReason.DefaultNotConfigured =>
                    new RuntimeCellIngressBaselineDefaultTargetNotConfigured(runtimeCellId),
                DeploymentTargetUnavailableReason.ConnectionUnavailable =>
                    new RuntimeCellIngressBaselineTargetConnectionUnavailable(runtimeCellId),
                _ => throw new ArgumentOutOfRangeException(nameof(targetUnavailable)),
            },
            RuntimeCellNetworkPolicyOwnershipConflict => new RuntimeCellIngressBaselinePolicyOwnershipConflict(
                runtimeCellId),
            RuntimeCellNetworkPolicyUnavailable failure => new RuntimeCellIngressBaselinePolicyUnavailable(
                runtimeCellId,
                failure.ClusterDidNotAnswer),
        };
    }
}
