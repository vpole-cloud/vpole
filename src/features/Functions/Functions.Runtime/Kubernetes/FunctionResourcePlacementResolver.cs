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

/// <param name="Compute">The values of the compute profile that a revision gets when it starts.</param>
public sealed record FunctionResourcePlacement(
    string ResourceDeploymentId,
    string RuntimeCellId,
    string DeploymentTargetId,
    string KubernetesNamespace,
    string IsolationScopeId,
    ResourceDeploymentComputeConfiguration Compute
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
    ///     other attempt, so the revision serves during it.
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
        cancellationToken);

    public Task<FunctionResourcePlacementOutcome> ResolveForStopAsync(
        FunctionApp app,
        CancellationToken cancellationToken = default) => ResolveAsync(app, _ => true, cancellationToken);

    private async Task<FunctionResourcePlacementOutcome> ResolveAsync(
        FunctionApp app,
        Func<ResourceDeploymentRuntimePlacementDto, bool> isReady,
        CancellationToken cancellationToken)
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
        if (placement.DesiredOperation != ResourceDeploymentDesiredOperation.Apply || !isReady(placement))
            return new FunctionResourcePlacementNotReady(app.Id);

        return new FunctionResourcePlacement(
            placement.DeploymentId,
            placement.RuntimeCellId,
            placement.DeploymentTargetId,
            placement.KubernetesNamespace,
            placement.IsolationScopeId,
            placement.Compute);
    }
}
