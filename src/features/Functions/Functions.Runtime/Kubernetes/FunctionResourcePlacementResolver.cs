// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.Functions.Runtime.Kubernetes;

/// <summary>The deployment belongs to the Function App, but does not allow this use of it now. It can later.</summary>
public sealed record FunctionResourcePlacementNotReady(
    string FunctionAppId
);

/// <summary>The deployment does not exist or belongs to another placement. Waiting does not change that.</summary>
public sealed record FunctionResourcePlacementMismatch(
    string FunctionAppId
);

/// <param name="ResourceDeploymentId">The deployment of the Function App.</param>
/// <param name="RuntimeCellId">The runtime cell of the deployment.</param>
/// <param name="DeploymentTargetId">The cluster.</param>
/// <param name="KubernetesNamespace">The namespace of the runtime cell.</param>
/// <param name="IsolationScopeId">The isolation scope of the deployment.</param>
/// <param name="Compute">The values of the compute profile that a revision gets when it starts.</param>
/// <param name="RunningPodsOnly">
///     The last checks of the deployment got no answer from the cluster. Pods that run may take traffic, but none may
///     be started or stopped, because the state of the network rules is not known.
/// </param>
public sealed record FunctionResourcePlacement(
    string ResourceDeploymentId,
    string RuntimeCellId,
    string DeploymentTargetId,
    string KubernetesNamespace,
    string IsolationScopeId,
    ResourceDeploymentComputeConfiguration Compute,
    bool RunningPodsOnly = false
);

public union FunctionResourcePlacementOutcome(
    FunctionResourcePlacement,
    FunctionResourcePlacementNotReady,
    FunctionResourcePlacementMismatch);

public interface IFunctionResourcePlacementResolver
{
    /// <summary>Where a new revision may start: the current deployment generation, policies included, is applied.</summary>
    Task<FunctionResourcePlacementOutcome> ResolveForStartAsync(
        FunctionApp app,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Where a revision that was already promoted takes traffic and scales. It does so while the deployment is only
    ///     being verified or updated, but not after the deployment failed. A retry of a failed deployment looks like any
    ///     other attempt, so the revision serves during it. When the only reason of the failures is a cluster that does
    ///     not answer, the result is a placement with <see cref="FunctionResourcePlacement.RunningPodsOnly" />.
    /// </summary>
    Task<FunctionResourcePlacementOutcome> ResolveForServingAsync(
        FunctionApp app,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Where a replaced revision may be stopped: always, unless the deployment is being deleted, which removes the
    ///     revision itself. Do not start pods there: the deployment may have failed.
    /// </summary>
    Task<FunctionResourcePlacementOutcome> ResolveForStopAsync(
        FunctionApp app,
        CancellationToken cancellationToken = default);
}

public sealed class FunctionResourcePlacementResolver(
    LoadExactResourceDeploymentRuntimePlacement loadPlacement
) : IFunctionResourcePlacementResolver
{
    public Task<FunctionResourcePlacementOutcome> ResolveForStartAsync(
        FunctionApp app,
        CancellationToken cancellationToken = default) => ResolveAsync(
        app,
        placement => placement.ServesAppliedGeneration,
        cancellationToken);

    public Task<FunctionResourcePlacementOutcome> ResolveForServingAsync(
        FunctionApp app,
        CancellationToken cancellationToken = default) => ResolveAsync(
        app,
        placement => placement.Status is ResourceDeploymentStatus.Applied or ResourceDeploymentStatus.Pending
            or ResourceDeploymentStatus.Reconciling,
        cancellationToken,
        placement => placement.KeepsServingWithoutAnswer);

    public Task<FunctionResourcePlacementOutcome> ResolveForStopAsync(
        FunctionApp app,
        CancellationToken cancellationToken = default) => ResolveAsync(app, _ => true, cancellationToken);

    private async Task<FunctionResourcePlacementOutcome> ResolveAsync(
        FunctionApp app,
        Func<ResourceDeploymentRuntimePlacementDto, bool> isReady,
        CancellationToken cancellationToken,
        Func<ResourceDeploymentRuntimePlacementDto, bool>? mayUseRunningPods = null)
    {
        var placement = await loadPlacement(
            new LoadExactResourceDeploymentRuntimePlacementRequest(
                TenantId: app.TenantId,
                ResourceType: FunctionResourceDeployment.ResourceType,
                ResourceId: app.Id,
                DeploymentId: app.Placement.ResourceDeploymentId),
            cancellationToken: cancellationToken);
        if (placement is null ||
            !string.Equals(placement.RuntimeCellId, app.Placement.RuntimeCellId, StringComparison.Ordinal) ||
            !string.Equals(placement.DeploymentTargetId, app.Placement.DeploymentTargetId, StringComparison.Ordinal))
            return new FunctionResourcePlacementMismatch(app.Id);
        var ready = isReady(placement);
        if (placement.DesiredOperation != ResourceDeploymentDesiredOperation.Apply ||
            (!ready && mayUseRunningPods?.Invoke(placement) is not true))
            return new FunctionResourcePlacementNotReady(app.Id);

        return new FunctionResourcePlacement(
            placement.DeploymentId,
            placement.RuntimeCellId,
            placement.DeploymentTargetId,
            placement.KubernetesNamespace,
            placement.IsolationScopeId,
            placement.Compute,
            RunningPodsOnly: !ready);
    }
}
