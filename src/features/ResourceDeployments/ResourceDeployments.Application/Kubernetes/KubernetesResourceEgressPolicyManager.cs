// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Kubernetes;

/// <summary>Keeps the one policy that lets a deployment's pods reach each other and the platform addresses.</summary>
internal sealed class KubernetesResourceEgressPolicyManager(
    KubernetesResourcePolicyWriter writer
)
{
    public async Task<ReconcileResourceEgressPolicyOutcome> InvokeAsync(
        ResourceEgressPolicyRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? missing = null;
        var written = await writer.InvokeAsync(
            request.Identity,
            closing: request.Rules is null,
            (_, target) =>
            {
                var configured = target.WorkloadConfiguration.NetworkDestinations;
                missing = request.Rules?.RequiredDestinations.FirstOrDefault(name => configured.Get(name) is null);
                return new ResolvedResourcePolicy(
                    ResourceEgressPolicyManifestBuilder.Build(
                        request.Identity with
                        {
                            TargetWorkloadConfigurationRevision = target.WorkloadConfiguration.Revision,
                        },
                        request.Rules,
                        configured),
                    AllowsTraffic: request.Rules is not null);
            },
            cancellationToken);

        return written switch
        {
            ResourcePolicyWriteOutcome.Applied when missing is not null =>
                new ResourceEgressPolicyDestinationUnavailable(missing),
            ResourcePolicyWriteOutcome.Applied => new ResourceEgressPolicyApplied(),
            _ => new ResourceEgressPolicyNotApplied(written == ResourcePolicyWriteOutcome.OwnershipConflict),
        };
    }
}
