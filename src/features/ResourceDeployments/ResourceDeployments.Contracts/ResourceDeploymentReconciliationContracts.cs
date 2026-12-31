// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Workloads;

namespace Pole.Features.ResourceDeployments.Contracts;

public sealed record ResourceDeploymentResolvedPlacementSnapshot(
    string DeploymentTargetId,
    long TargetWorkloadConfigurationRevision,
    string KubernetesNamespace,
    ResourceDeploymentIngressConfiguration? Ingress,
    ResourceDeploymentStorageConfiguration? Storage,
    ResourceDeploymentComputeConfiguration Compute
);

public sealed record ResourceDeploymentReconciliationSnapshot(
    string Id,
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId,
    string ResourceGroupId,
    string IsolationScopeId,
    string RuntimeCellId,
    long ResourceRevision,
    int FixedReplicas,
    long DesiredGeneration,
    DateTime UpdatedAtUtc,
    ResourceDeploymentResolvedPlacementSnapshot Placement
);

public sealed record ResourceDeploymentReconciliationContext(
    ResourceDeploymentReconciliationSnapshot Deployment
);

public interface IResourceDeploymentAdapter
{
    /// <summary>
    ///     The outbound traffic this deployment needs, opened before <see cref="ApplyAsync" /> and closed after
    ///     <see cref="DeleteAsync" />. Everything else is denied, so the default suits a workload that only uses
    ///     declared connections.
    /// </summary>
    Task<ResourceEgressRules> ResolveEgressAsync(
        ResourceDeploymentReconciliationContext context,
        CancellationToken cancellationToken = default) => Task.FromResult(ResourceEgressRules.None);

    /// <summary>
    ///     The TCP ports with metrics that this deployment declares. The telemetry collector of the target reaches them,
    ///     and nobody else does. The default suits a workload without metrics.
    /// </summary>
    Task<ImmutableList<NetworkPort>> ResolveMetricsPortsAsync(
        ResourceDeploymentReconciliationContext context,
        CancellationToken cancellationToken = default) => Task.FromResult(ImmutableList<NetworkPort>.Empty);

    Task<ResourceDeploymentAdapterResult> ApplyAsync(
        ResourceDeploymentReconciliationContext context,
        CancellationToken cancellationToken = default);

    Task<ResourceDeploymentAdapterResult> DeleteAsync(
        ResourceDeploymentReconciliationContext context,
        CancellationToken cancellationToken = default);
}

public abstract record ResourceDeploymentAdapterResult
{
    private ResourceDeploymentAdapterResult()
    {
    }

    public sealed record Succeeded(
        ImmutableList<ResourceDeploymentEndpointDto> Endpoints
    ) : ResourceDeploymentAdapterResult
    {
        public static Succeeded Create(IEnumerable<ResourceDeploymentEndpointDto>? endpoints = null) =>
            new((endpoints ?? []).ToImmutableList());
    }

    /// <param name="FailureCode">The stable code of the failure.</param>
    /// <param name="FailureMessage">The message for the user.</param>
    /// <param name="Retryable">Whether a later attempt can succeed.</param>
    /// <param name="ClusterDidNotAnswer">
    ///     The only reason is a missing answer of the cluster. A workload that already serves may then go on. Any doubt,
    ///     and any failure of the network rules, means false.
    /// </param>
    public sealed record Failed(
        string FailureCode,
        string FailureMessage,
        bool Retryable,
        bool ClusterDidNotAnswer = false
    ) : ResourceDeploymentAdapterResult
    {
        public static Failed Create(
            string failureCode,
            string failureMessage,
            bool retryable = true,
            bool clusterDidNotAnswer = false)
        {
            if (string.IsNullOrWhiteSpace(failureCode))
                throw new ArgumentException("Failure code is required.", nameof(failureCode));
            if (string.IsNullOrWhiteSpace(failureMessage))
                throw new ArgumentException("Failure message is required.", nameof(failureMessage));

            return new Failed(failureCode.Trim(), failureMessage.Trim(), retryable, clusterDidNotAnswer);
        }
    }
}

public sealed record ResourceDeploymentAdapterDescriptor(
    ResourceTypeId ResourceType,
    ResourcePlacementCapability PlacementCapability,
    Type AdapterType
)
{
    public static ResourceDeploymentAdapterDescriptor Create<TAdapter>(
        ResourceTypeId resourceType,
        ResourcePlacementCapability placementCapability)
        where TAdapter : class, IResourceDeploymentAdapter => new(resourceType, placementCapability, typeof(TAdapter));
}
