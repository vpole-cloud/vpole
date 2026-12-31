// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using Microsoft.Extensions.Logging;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Application.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Reconciliation;

public sealed class ResourceDeploymentReconciler(
    ClaimResourceDeployment claimResourceDeployment,
    PersistResourceDeploymentSuccess persistResourceDeploymentSuccess,
    PersistResourceDeploymentFailure persistResourceDeploymentFailure,
    LoadResourcePlacement loadResourcePlacement,
    ResolveResourceDeploymentAdapter resolveResourceDeploymentAdapter,
    LookupDeploymentTarget lookupDeploymentTarget,
    EnsureRuntimeCellIngressBaseline ensureRuntimeCellIngressBaseline,
    ReconcileResourceEgressPolicy reconcileResourceEgressPolicy,
    ReconcileResourceMetricsPolicy reconcileResourceMetricsPolicy,
    RemoveResourcePolicies removeResourcePolicies,
    ResourceDeploymentMetrics metrics,
    ILogger<ResourceDeploymentReconciler> logger
)
{
    private const string KubernetesFailureMessage = "Kubernetes could not complete the resource deployment operation.";

    public async Task HandleAsync(
        string tenantId,
        string deploymentId,
        string runtimeCellId,
        long generation,
        ResourceDeploymentOperation operation,
        CancellationToken cancellationToken = default)
    {
        var claimed = await claimResourceDeployment(
            tenantId,
            deploymentId,
            runtimeCellId,
            generation,
            operation,
            cancellationToken);
        if (claimed is null)
            return;
        metrics.RecordAttempt(claimed.ResourceType, operation);

        var runtimeCell = await loadResourcePlacement(claimed.TenantId, claimed.RuntimeCellId, cancellationToken);
        if (runtimeCell is null ||
            !string.Equals(
                runtimeCell.DeploymentTargetId,
                claimed.ResolvedPlacement.DeploymentTargetId,
                StringComparison.Ordinal) || !string.Equals(
                runtimeCell.KubernetesNamespace,
                claimed.ResolvedPlacement.KubernetesNamespace,
                StringComparison.Ordinal))
        {
            await PersistFailureAsync(
                claimed,
                generation,
                operation,
                "PlacementOwnershipMismatch",
                "The persisted runtime-cell placement does not match the resource deployment.",
                retryable: false,
                cancellationToken);
            return;
        }

        if (operation == ResourceDeploymentOperation.Apply && runtimeCell.State != ResourcePlacementState.Ready)
        {
            await PersistFailureAsync(
                claimed,
                generation,
                operation,
                "RuntimeCellNotReady",
                "The resource deployment runtime cell is not ready.",
                retryable: true,
                cancellationToken,
                runtimeCell.FailedOnlyWithoutAnswer);
            return;
        }

        // Admission can be revoked after the deployment request was queued. Recheck before
        // creating/updating workloads; deletion remains possible on an unverified target.
        if (operation == ResourceDeploymentOperation.Apply)
        {
            var targetResult = await lookupDeploymentTarget(
                claimed.ResolvedPlacement.DeploymentTargetId,
                cancellationToken);
            if (targetResult is not DeploymentTargetLookupDto target)
            {
                await PersistFailureAsync(
                    claimed,
                    generation,
                    operation,
                    "DeploymentTargetNotFound",
                    "The cluster is unavailable.",
                    retryable: true,
                    cancellationToken);
                return;
            }

            if (!target.Enabled)
            {
                await PersistFailureAsync(
                    claimed,
                    generation,
                    operation,
                    "DeploymentTargetDisabled",
                    "The cluster is disabled.",
                    retryable: true,
                    cancellationToken);
                return;
            }

            if (!target.NetworkPolicy.AllowsWorkloads)
            {
                await PersistFailureAsync(
                    claimed,
                    generation,
                    operation,
                    "NetworkPolicyEnforcementRequired",
                    "NetworkPolicy enforcement has not been established for the cluster.",
                    retryable: true,
                    cancellationToken);
                return;
            }

            EnsureRuntimeCellIngressBaselineOutcome ingressBaseline;
            try
            {
                ingressBaseline = await ensureRuntimeCellIngressBaseline(
                    new EnsureRuntimeCellIngressBaselineRequest(
                        TenantId: claimed.TenantId,
                        RuntimeCellId: claimed.RuntimeCellId,
                        DeploymentTargetId: claimed.ResolvedPlacement.DeploymentTargetId,
                        KubernetesNamespace: claimed.ResolvedPlacement.KubernetesNamespace),
                    cancellationToken: cancellationToken);
            }
            catch (Exception exception) when (claimed.StoppedSinceSuccess &&
                                              IsWithoutUsableAnswer(exception, cancellationToken))
            {
                // Until the lease ends, the deployment would look like one that is only being checked, and its workload
                // would serve again. For any other deployment exactly that is right, so there the exception escapes.
                await PersistFailureAsync(
                    claimed,
                    generation,
                    operation,
                    exception switch
                    {
                        OperationCanceledException => "KubernetesRequestTimedOut",
                        HttpRequestException or IOException => "KubernetesTransportFailed",
                        _ => "KubernetesRequestFailed",
                    },
                    KubernetesFailureMessage,
                    retryable: true,
                    cancellationToken);
                return;
            }

            (string Code, string Message, bool Retryable)? baselineFailure = ingressBaseline switch
            {
                null => throw new InvalidOperationException("The ingress baseline returned no outcome."),
                RuntimeCellIngressBaselineReady => null,
                RuntimeCellIngressBaselineTargetNotFound => ("DeploymentTargetNotFound",
                    "The Kubernetes client of the cluster is unavailable.", true),
                RuntimeCellIngressBaselineTargetDisabled => ("DeploymentTargetDisabled",
                    "The Kubernetes client of the cluster is unavailable.", true),
                RuntimeCellIngressBaselineDefaultTargetNotConfigured => ("DeploymentTargetDefaultNotConfigured",
                    "The Kubernetes client of the cluster is unavailable.", true),
                RuntimeCellIngressBaselineTargetConnectionUnavailable => ("DeploymentTargetConnectionUnavailable",
                    "The Kubernetes client of the cluster is unavailable.", true),
                RuntimeCellIngressBaselinePlacementMismatch => ("IngressBaselinePlacementMismatch",
                    "The runtime-cell ingress baseline belongs to another placement.", false),
                RuntimeCellIngressBaselineNotReady or RuntimeCellIngressBaselineNamespaceOwnershipConflict
                    or RuntimeCellIngressBaselineNamespaceUnavailable
                    or RuntimeCellIngressBaselinePolicyOwnershipConflict
                    or RuntimeCellIngressBaselinePolicyUnavailable => ("IngressBaselineUnavailable",
                        "The runtime-cell ingress baseline could not be established.", true),
            };
            if (baselineFailure is { } failure)
            {
                await PersistFailureAsync(
                    claimed,
                    generation,
                    operation,
                    failure.Code,
                    failure.Message,
                    failure.Retryable,
                    cancellationToken,
                    ingressBaseline is RuntimeCellIngressBaselineNotReady { ClusterDidNotAnswer: true }
                        or RuntimeCellIngressBaselineNamespaceUnavailable { ClusterDidNotAnswer: true }
                        or RuntimeCellIngressBaselinePolicyUnavailable { ClusterDidNotAnswer: true });
                return;
            }
        }

        var (adapter, placementCapability) = resolveResourceDeploymentAdapter(claimed.ResourceType);
        if (placementCapability != claimed.PlacementCapability)
        {
            await PersistFailureAsync(
                claimed,
                generation,
                operation,
                "PlacementCapabilityMismatch",
                "The persisted placement capability does not match the registered resource adapter.",
                retryable: false,
                cancellationToken);
            return;
        }

        var context = new ResourceDeploymentReconciliationContext(claimed.ToReconciliationSnapshot());
        var adapterStartedTimestamp = Stopwatch.GetTimestamp();
        ResourceDeploymentAdapterResult result;
        try
        {
            result = operation == ResourceDeploymentOperation.Apply
                ? await ApplyAsync(adapter, context, cancellationToken)
                : await DeleteAsync(adapter, context, runtimeCell.State, cancellationToken);
        }
        catch (DeploymentTargetUnavailableException exception)
        {
            await PersistFailureAsync(
                claimed,
                generation,
                operation,
                $"DeploymentTarget{exception.Reason}",
                "The Kubernetes client of the cluster is unavailable.",
                retryable: true,
                cancellationToken);
            return;
        }
        catch (HttpOperationException exception)
        {
            await PersistAdapterInfrastructureFailureAsync(
                claimed,
                generation,
                operation,
                adapterStartedTimestamp,
                "KubernetesRequestFailed",
                KubernetesAnswer.IsMissing(exception),
                cancellationToken);
            return;
        }
        catch (HttpRequestException exception)
        {
            await PersistAdapterInfrastructureFailureAsync(
                claimed,
                generation,
                operation,
                adapterStartedTimestamp,
                "KubernetesTransportFailed",
                KubernetesAnswer.IsMissing(exception),
                cancellationToken);
            return;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            await PersistAdapterInfrastructureFailureAsync(
                claimed,
                generation,
                operation,
                adapterStartedTimestamp,
                "KubernetesRequestTimedOut",
                KubernetesAnswer.IsMissing(exception),
                cancellationToken);
            return;
        }

        switch (result)
        {
            case ResourceDeploymentAdapterResult.Succeeded succeeded:
                metrics.RecordCompletion(claimed.ResourceType, operation, adapterStartedTimestamp);
                await PersistSuccessAsync(
                    claimed,
                    generation,
                    operation,
                    succeeded.Endpoints.Select(endpoint => endpoint.ToDomain()),
                    cancellationToken);
                break;
            case ResourceDeploymentAdapterResult.Failed failed:
                metrics.RecordFailure(claimed.ResourceType, operation, adapterStartedTimestamp);
                await PersistFailureAsync(
                    claimed,
                    generation,
                    operation,
                    failed.FailureCode,
                    failed.FailureMessage,
                    failed.Retryable,
                    cancellationToken,
                    failed.ClusterDidNotAnswer);
                break;
            default:
                throw new InvalidOperationException($"Unsupported adapter result '{result.GetType().FullName}'.");
        }
    }

    private async Task<ResourceDeploymentAdapterResult> ApplyAsync(
        IResourceDeploymentAdapter adapter,
        ResourceDeploymentReconciliationContext context,
        CancellationToken cancellationToken)
    {
        var rules = await adapter.ResolveEgressAsync(context, cancellationToken);
        var egress = await reconcileResourceEgressPolicy(
            ResourceEgressPolicyRequest.Create(context.Deployment, rules),
            cancellationToken);
        if (EgressFailure(egress) is { } failure)
            return failure;

        var metricsPorts = await adapter.ResolveMetricsPortsAsync(context, cancellationToken);
        var metricsAccess = await reconcileResourceMetricsPolicy(context.Deployment, metricsPorts, cancellationToken);
        return metricsAccess is ResourceIngressPolicyApplied
            ? await adapter.ApplyAsync(context, cancellationToken)
            : ResourceDeploymentAdapterResult.Failed.Create(
                "MetricsPolicyReconciliationFailed",
                "Kubernetes could not reconcile the network policy of the metrics ports.",
                retryable: metricsAccess is not ResourceIngressPolicyOwnershipConflict,
                clusterDidNotAnswer: metricsAccess is ResourceIngressPolicyUnavailable { ClusterDidNotAnswer: true });
    }

    // Pods may still need their addresses to stop cleanly, so egress closes only after the workload is deleted.
    private async Task<ResourceDeploymentAdapterResult> DeleteAsync(
        IResourceDeploymentAdapter adapter,
        ResourceDeploymentReconciliationContext context,
        ResourcePlacementState cellState,
        CancellationToken cancellationToken)
    {
        var deleted = await adapter.DeleteAsync(context, cancellationToken);
        if (deleted is not ResourceDeploymentAdapterResult.Succeeded)
            return deleted;

        var request = ResourceEgressPolicyRequest.Create(context.Deployment, rules: null);
        var egress = await reconcileResourceEgressPolicy(request, cancellationToken);
        if (EgressFailure(egress) is { } failure)
            return failure;

        switch (await removeResourcePolicies(request.Identity, cellState, cancellationToken))
        {
            case ResourcePoliciesRemoved:
                return deleted;
            case ResourcePoliciesLeftClosed left:
                logger.LogWarning(
                    "Closed network policies of deleted resource deployment {ResourceDeploymentId} stay in place, because its runtime cell cannot confirm the namespace baseline: {Reason}",
                    context.Deployment.Id,
                    left.Reason);
                return deleted;
            case ResourcePoliciesRemovalPending:
                return ResourceDeploymentAdapterResult.Failed.Create(
                    "NetworkPolicyRemovalPending",
                    "The network policies of the deleted workload could not be removed yet.");
            default:
                throw new InvalidOperationException("The network policy removal returned no outcome.");
        }
    }

    private static ResourceDeploymentAdapterResult? EgressFailure(ReconcileResourceEgressPolicyOutcome outcome) =>
        outcome switch
        {
            ResourceEgressPolicyApplied => null,
            ResourceEgressPolicyNotApplied failure => ResourceDeploymentAdapterResult.Failed.Create(
                "EgressPolicyReconciliationFailed",
                "Kubernetes could not reconcile the egress policy.",
                retryable: !failure.OwnershipConflict,
                clusterDidNotAnswer: failure.ClusterDidNotAnswer),
            ResourceEgressPolicyDestinationUnavailable missing => ResourceDeploymentAdapterResult.Failed.Create(
                "NetworkDestinationUnavailable",
                $"The cluster does not configure the network destination '{missing.Destination}'."),
            ResourceEgressPolicyApiServerUnknown => ResourceDeploymentAdapterResult.Failed.Create(
                "KubernetesApiAddressUnavailable",
                "vPole could not read the address of the Kubernetes API server, which internet access must keep closed."),
        };

    private static bool IsWithoutUsableAnswer(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException or IOException or JsonException or KubernetesException ||
        (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private async Task PersistAdapterInfrastructureFailureAsync(
        ResourceDeployment claimed,
        long generation,
        ResourceDeploymentOperation operation,
        long adapterStartedTimestamp,
        string failureCode,
        bool clusterDidNotAnswer,
        CancellationToken cancellationToken)
    {
        metrics.RecordFailure(claimed.ResourceType, operation, adapterStartedTimestamp);
        logger.LogWarning(
            "Resource deployment {ResourceDeploymentId} adapter reported infrastructure failure {FailureCode}",
            claimed.Id,
            failureCode);
        await PersistFailureAsync(
            claimed,
            generation,
            operation,
            failureCode,
            KubernetesFailureMessage,
            retryable: true,
            cancellationToken,
            clusterDidNotAnswer);
    }

    private async Task PersistSuccessAsync(
        ResourceDeployment claimed,
        long generation,
        ResourceDeploymentOperation operation,
        IEnumerable<ResourceDeploymentEndpoint> endpoints,
        CancellationToken cancellationToken)
    {
        await persistResourceDeploymentSuccess(claimed, generation, operation, endpoints.ToArray(), cancellationToken);
    }

    private async Task PersistFailureAsync(
        ResourceDeployment claimed,
        long generation,
        ResourceDeploymentOperation operation,
        string failureCode,
        string failureMessage,
        bool retryable,
        CancellationToken cancellationToken,
        bool clusterDidNotAnswer = false)
    {
        if (clusterDidNotAnswer && operation == ResourceDeploymentOperation.Apply &&
            claimed.OnlyMissingAnswersSinceSuccess)
            logger.LogWarning(
                "[resource-deployment-no-answer] The cluster did not answer the check of resource deployment {ResourceDeploymentId} ({FailureCode}). What already runs may keep serving on its last known state",
                claimed.Id,
                failureCode);
        await persistResourceDeploymentFailure(
            claimed,
            generation,
            operation,
            failureCode,
            failureMessage,
            retryable,
            clusterDidNotAnswer,
            cancellationToken);
    }
}
