// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Kubernetes;

internal static class ResourceEgressPolicyManifestBuilder
{
    public const string Purpose = "egress";

    /// <param name="identity">The deployment whose pods the policy selects.</param>
    /// <param name="rules">Null builds a policy that allows nothing.</param>
    /// <param name="configured">The current destinations of the deployment target.</param>
    /// <param name="apiServer">The addresses of the API server, which internet access never opens.</param>
    public static V1NetworkPolicy Build(
        ResourcePolicyIdentity identity,
        ResourceEgressRules? rules,
        DeploymentTargetNetworkDestinationsDto configured,
        IReadOnlyCollection<IPAddress> apiServer)
    {
        var podLabels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PoleMetadataKeys.TenantId] = identity.TenantId,
            [PoleMetadataKeys.RuntimeCellId] = identity.RuntimeCellId,
            [PoleMetadataKeys.ResourceDeploymentId] = identity.ResourceDeploymentId,
        };
        var egress = new List<V1NetworkPolicyEgressRule>();
        if (rules is not null)
        {
            // Without a namespace selector the peer is limited to the policy's own namespace.
            if (rules.PeerTcpPorts.Count > 0)
                egress.Add(
                    new V1NetworkPolicyEgressRule
                    {
                        To =
                        [
                            new V1NetworkPolicyPeer { PodSelector = new V1LabelSelector { MatchLabels = podLabels } },
                        ],
                        Ports = rules.PeerTcpPorts
                            .Select(port => port.Value)
                            .Order()
                            .Select(port => Port("TCP", port))
                            .ToList(),
                    });

            egress.AddRange(
                rules.RequiredDestinations
                    .Concat(rules.OptionalDestinations)
                    .Order(StringComparer.Ordinal)
                    .Select(configured.Get)
                    .OfType<DeploymentTargetNetworkDestinationDto>()
                    .Select(destination => DeploymentTargetEgressRules.To(destination, "TCP")));
            if (configured.Get(DeploymentTargetNetworkDestinationsDto.ClusterDnsName) is { } dns)
                egress.Add(DeploymentTargetEgressRules.To(dns, "UDP", "TCP"));
            if (rules.InternetAccess)
                egress.Add(DeploymentTargetEgressRules.PublicIPv4(configured, apiServer));
        }

        return new V1NetworkPolicy
        {
            ApiVersion = "networking.k8s.io/v1",
            Kind = "NetworkPolicy",
            Metadata = ResourcePolicyMetadata.Create(identity, Purpose),
            Spec = new V1NetworkPolicySpec
            {
                PodSelector = new V1LabelSelector { MatchLabels = podLabels },
                PolicyTypes = ["Egress"],
                Egress = egress,
            },
        };
    }

    private static V1NetworkPolicyPort Port(string protocol, int port) => new() { Protocol = protocol, Port = port };
}
