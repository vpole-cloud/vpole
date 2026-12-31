// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Placements;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Workloads;

namespace Pole.Features.ResourceDeployments.Application.Kubernetes;

internal sealed class KubernetesResourceIngressPolicyManager(
    LoadPolicyDeployment loadDeployment,
    LookupDeploymentTarget lookupDeploymentTarget,
    EnsureRuntimeCellIngressBaseline ensureRuntimeCellIngressBaseline,
    IKubernetesClientProvider kubernetesClientProvider,
    ResourceIngressPolicyCatalog catalog
)
{
    private readonly KubernetesResourcePolicyWriter writer = new(
        loadDeployment,
        lookupDeploymentTarget,
        ensureRuntimeCellIngressBaseline,
        kubernetesClientProvider);

    public Task<ReconcileResourceIngressPolicyOutcome> InvokeAsync(
        ResourceIngressPolicyRequest request,
        CancellationToken cancellationToken = default) =>
        InvokeAsync(request, catalog.Resolve(request), cancellationToken);

    /// <summary>The <see cref="ReconcileResourceMetricsPolicy" /> contract.</summary>
    public Task<ReconcileResourceIngressPolicyOutcome> InvokeMetricsAsync(
        ResourceDeploymentReconciliationSnapshot deployment,
        ImmutableList<NetworkPort> ports,
        CancellationToken cancellationToken = default) => InvokeAsync(
        ResourceMetricsPolicy.Request(deployment, ports),
        ResourceMetricsPolicy.Definition(deployment.ResourceType),
        cancellationToken);

    private async Task<ReconcileResourceIngressPolicyOutcome> InvokeAsync(
        ResourceIngressPolicyRequest request,
        ResourceIngressPolicyDefinition definition,
        CancellationToken cancellationToken)
    {
        ValidateRequest(request, definition);

        var closing = request.AllowedTcpPorts.Count == 0;
        var publicStateChanged = false;
        var sourceUnavailable = false;
        var written = await writer.InvokeAsync(
            Identity(request),
            closing,
            (deployment, target) =>
            {
                var source = definition.ResolveSource(request, TargetSources(target));
                publicStateChanged = definition.RequiresIngressPlacement && !closing &&
                    deployment.ResolvedPlacement.Ingress is null;
                sourceUnavailable = !closing && source is null;
                var allowTraffic = !publicStateChanged && !sourceUnavailable && !closing;
                var current = request with
                {
                    TargetWorkloadConfigurationRevision = target.WorkloadConfiguration.Revision,
                    AllowedTcpPorts = allowTraffic ? request.AllowedTcpPorts : [],
                };
                return new ResolvedResourcePolicy(
                    ResourceIngressPolicyManifestBuilder.Build(current, allowTraffic ? source : null, definition),
                    allowTraffic,
                    CreatesClosed: !definition.SourceIsOptional);
            },
            cancellationToken);

        return written switch
        {
            ResourcePolicyWriteOutcome.Applied when publicStateChanged => new ResourceIngressPolicyStaleRevision(),
            ResourcePolicyWriteOutcome.Applied when sourceUnavailable && !definition.SourceIsOptional =>
                new ResourceIngressPolicySourceUnavailable(),
            ResourcePolicyWriteOutcome.Applied => new ResourceIngressPolicyApplied(),
            ResourcePolicyWriteOutcome.StaleRevision => new ResourceIngressPolicyStaleRevision(),
            ResourcePolicyWriteOutcome.PlacementMismatch => new ResourceIngressPolicyPlacementMismatch(),
            ResourcePolicyWriteOutcome.OwnershipConflict => new ResourceIngressPolicyOwnershipConflict(),
            ResourcePolicyWriteOutcome.Unavailable => new ResourceIngressPolicyUnavailable(),
            ResourcePolicyWriteOutcome.NoAnswer => new ResourceIngressPolicyUnavailable(ClusterDidNotAnswer: true),
            _ => throw new InvalidOperationException($"Unknown policy write outcome: {written}."),
        };
    }

    internal static ResourcePolicyIdentity Identity(ResourceIngressPolicyRequest request) => new(
        request.TenantId,
        request.ResourceType,
        request.ResourceId,
        request.ResourceDeploymentId,
        request.RuntimeCellId,
        request.DeploymentTargetId,
        request.KubernetesNamespace,
        request.DeploymentDesiredGeneration,
        request.TargetWorkloadConfigurationRevision);

    private static ResourceIngressPolicyTargetSources TargetSources(DeploymentTargetLookupDto target) => new(
        target.WorkloadConfiguration.NetworkSources.Entries.ToDictionary(
            entry => entry.Key,
            entry => entry.Value switch
            {
                DeploymentTargetPodNetworkSourceDto pod => (ResourceIngressPolicyNetworkSource)
                    new ResourceIngressPolicyPodSource(pod.Namespace, pod.PodLabels),
                DeploymentTargetCidrNetworkSourceDto cidr => new ResourceIngressPolicyCidrSource(cidr.Cidr),
                null => null,
            },
            StringComparer.Ordinal));

    private static void ValidateRequest(
        ResourceIngressPolicyRequest request,
        ResourceIngressPolicyDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.AllowedTcpPorts);
        if (request.DeploymentDesiredGeneration < 1 || request.TargetWorkloadConfigurationRevision < 1 ||
            request.AllowedTcpPorts.Any(port => port.Value is < 1 or > 65535))
            throw new ArgumentException("Ingress policy revision or TCP port is invalid.", nameof(request));

        if (request.AllowedTcpPorts.Count > 0 && !definition.AllowsPorts(request.AllowedTcpPorts))
            throw new ArgumentException("Ingress policy ports do not match the provider path.", nameof(request));
    }
}
