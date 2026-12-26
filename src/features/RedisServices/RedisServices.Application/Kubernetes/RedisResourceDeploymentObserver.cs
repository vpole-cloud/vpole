// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.RedisServices.Application.Kubernetes;

public sealed class RedisResourceDeploymentObserver(
    LoadRedisById loadResource,
    IKubernetesClientProvider clients
) : IResourceDeploymentObserver, IResourceDeploymentDiagnosticsProvider, IResourceDeploymentBoundObserver
{
    public async Task<ResourceDeploymentBoundObservation> ObserveBoundAsync(
        ResourceDeploymentObservationContext context,
        string bindingId,
        CancellationToken cancellationToken = default)
    {
        var deployment = context.Deployment;
        if (deployment.ResourceType != RedisResourceDeployment.ResourceType)
            return new ResourceDeploymentBoundObservation(
                null,
                new UnavailableWorkloadObservation("ResourceTypeMismatch"));
        var resource = await loadResource(deployment.TenantId, deployment.ResourceId, cancellationToken);
        if (resource is null)
            return new ResourceDeploymentBoundObservation(null, new UnavailableWorkloadObservation("ResourceNotFound"));
        var identity = new WorkloadIdentityLabels(
            deployment.TenantId,
            deployment.ResourceGroupId,
            deployment.IsolationScopeId,
            deployment.RuntimeCellId,
            deployment.Placement.DeploymentTargetId,
            RedisResourceDeployment.KubernetesResourceTypeLabel,
            deployment.ResourceId,
            deployment.Id);
        var client = await clients.GetAsync(deployment.Placement.DeploymentTargetId, cancellationToken);
        var namespaceName = deployment.Placement.KubernetesNamespace;
        if (!await MatchesAsync())
            return Changed();
        var observed = await KubernetesWorkloadObservation.StatefulSetAsync(
            client,
            RedisInKubernetes.BuildStatefulSetName(resource.Name),
            namespaceName,
            identity,
            deployment.DesiredGeneration,
            cancellationToken);
        var workload = await KubernetesWorkloadDiagnostics.StatefulSetAsync(
            client,
            RedisInKubernetes.BuildStatefulSetName(resource.Name),
            namespaceName,
            identity,
            deployment.DesiredGeneration,
            cancellationToken);
        if (workload?.Controller.Uid != bindingId)
            return Changed();
        var diagnostics = await KubernetesWorkloadDiagnostics.DiscoverAsync(workload, cancellationToken);
        if (!await MatchesAsync())
            return Changed();
        return new ResourceDeploymentBoundObservation(bindingId, observed)
        {
            Diagnostics = diagnostics,
        };

        Task<bool> MatchesAsync() => KubernetesWorkloadObservation.MatchesStatefulSetBindingAsync(
            client,
            RedisInKubernetes.BuildStatefulSetName(resource.Name),
            namespaceName,
            identity,
            bindingId,
            cancellationToken);

        static ResourceDeploymentBoundObservation Changed() => new(
            null,
            new UnavailableWorkloadObservation("BindingChanged"))
        {
            Diagnostics = new UnavailableWorkloadDiagnostics("BindingChanged"),
        };
    }

    public async Task<WorkloadDiagnostics> DiscoverAsync(
        ResourceDeploymentReconciliationSnapshot deployment,
        CancellationToken cancellationToken = default) => await KubernetesWorkloadDiagnostics.DiscoverAsync(
        await ResolveDiagnosticsAsync(deployment, cancellationToken),
        cancellationToken);

    public Task<RuntimeLogOpenResult> OpenLogsAsync(
        ResourceDeploymentReconciliationSnapshot deployment,
        RuntimeLogSelection selection,
        CancellationToken cancellationToken = default) => KubernetesWorkloadDiagnostics.OpenAsync(
        ct => ResolveDiagnosticsAsync(deployment, ct),
        selection,
        cancellationToken);

    public Task<WorkloadObservation> ObserveAsync(
        ResourceDeploymentReconciliationSnapshot deployment,
        CancellationToken cancellationToken = default) => ObserveAsync(deployment, true, cancellationToken);

    public Task<WorkloadObservation> ObserveWithoutEventsAsync(
        ResourceDeploymentReconciliationSnapshot deployment,
        CancellationToken cancellationToken = default) => ObserveAsync(deployment, false, cancellationToken);

    private async Task<WorkloadObservation> ObserveAsync(
        ResourceDeploymentReconciliationSnapshot deployment,
        bool withEvents,
        CancellationToken cancellationToken)
    {
        if (deployment.ResourceType != RedisResourceDeployment.ResourceType)
            return new UnavailableWorkloadObservation("ResourceTypeMismatch");
        var resource = await loadResource(deployment.TenantId, deployment.ResourceId, cancellationToken);
        if (resource is null)
            return new UnavailableWorkloadObservation("ResourceNotFound");
        var identity = new WorkloadIdentityLabels(
            deployment.TenantId,
            deployment.ResourceGroupId,
            deployment.IsolationScopeId,
            deployment.RuntimeCellId,
            deployment.Placement.DeploymentTargetId,
            RedisResourceDeployment.KubernetesResourceTypeLabel,
            deployment.ResourceId,
            deployment.Id);
        var client = await clients.GetAsync(deployment.Placement.DeploymentTargetId, cancellationToken);
        return await KubernetesWorkloadObservation.StatefulSetAsync(
            client,
            RedisInKubernetes.BuildStatefulSetName(resource.Name),
            deployment.Placement.KubernetesNamespace,
            identity,
            deployment.DesiredGeneration,
            cancellationToken,
            withEvents);
    }

    private async Task<OwnedKubernetesWorkload?> ResolveDiagnosticsAsync(
        ResourceDeploymentReconciliationSnapshot deployment,
        CancellationToken ct)
    {
        if (deployment.ResourceType != RedisResourceDeployment.ResourceType)
            return null;
        var resource = await loadResource(deployment.TenantId, deployment.ResourceId, ct);
        if (resource is null)
            return null;
        var identity = new WorkloadIdentityLabels(
            deployment.TenantId,
            deployment.ResourceGroupId,
            deployment.IsolationScopeId,
            deployment.RuntimeCellId,
            deployment.Placement.DeploymentTargetId,
            RedisResourceDeployment.KubernetesResourceTypeLabel,
            deployment.ResourceId,
            deployment.Id);
        var client = await clients.GetAsync(deployment.Placement.DeploymentTargetId, ct);
        return await KubernetesWorkloadDiagnostics.StatefulSetAsync(
            client,
            RedisInKubernetes.BuildStatefulSetName(resource.Name),
            deployment.Placement.KubernetesNamespace,
            identity,
            deployment.DesiredGeneration,
            ct);
    }
}
