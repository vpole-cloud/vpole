// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Kubernetes;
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

        RuntimeCellEnsureOutcome result;
        try
        {
            result = await ensureNamespace(cell, cancellationToken);
        }
        catch (Exception exception) when (!cell.OnlyMissingAnswersSinceReady &&
                                          KubernetesAnswer.MarkUnrepairedRule(exception))
        {
            // The filter only marks the exception, so that the caller does not take it for a missing answer either.
            throw;
        }
        catch (Exception exception) when (!KubernetesAnswer.IsMissing(exception))
        {
            await persistence.RecordOtherFailureAsync(cell);
            throw;
        }

        if (result is not Unit && !RuntimeCellLifecyclePersistence.ClusterDidNotAnswer(result))
            await persistence.RecordOtherFailureAsync(cell);

        // An earlier check may have seen a failure and ended without a result. A missing answer now does not excuse that.
        return result switch
        {
            Unit => new RuntimeCellIngressBaselineReady(),
            RuntimeCellNamespaceOwnershipConflict => new RuntimeCellIngressBaselineNamespaceOwnershipConflict(
                runtimeCellId),
            RuntimeCellNamespaceUnavailable failure => new RuntimeCellIngressBaselineNamespaceUnavailable(
                runtimeCellId,
                failure.ClusterDidNotAnswer && cell.OnlyMissingAnswersSinceReady),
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
                failure.ClusterDidNotAnswer && cell.OnlyMissingAnswersSinceReady),
        };
    }
}
