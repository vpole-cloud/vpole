// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Kubernetes;

internal static class ResourceEgressPolicyManifestBuilder
{
    public const string Purpose = "egress";

    private const string AllIPv4 = "0.0.0.0/0";

    // The IPv4 blocks that IANA registers as not globally reachable, multicast and reserved addresses,
    // and platform endpoints outside these blocks.
    private static readonly IPNetwork[] NonPublicRanges =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("192.0.2.0/24"),
        IPNetwork.Parse("192.88.99.0/24"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("198.18.0.0/15"),
        IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("240.0.0.0/4"),
        // The Azure host endpoint: a public address that exposes the configuration of the virtual machine.
        IPNetwork.Parse("168.63.129.16/32"),
    ];

    /// <param name="identity">The deployment whose pods the policy selects.</param>
    /// <param name="rules">Null builds a policy that allows nothing.</param>
    /// <param name="configured">The current destinations of the deployment target.</param>
    public static V1NetworkPolicy Build(
        ResourcePolicyIdentity identity,
        ResourceEgressRules? rules,
        DeploymentTargetNetworkDestinationsDto configured)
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
                    .Select(destination => ToRule(destination, "TCP")));
            if (configured.Get(DeploymentTargetNetworkDestinationsDto.ClusterDnsName) is { } dns)
                egress.Add(ToRule(dns, "UDP", "TCP"));
            if (rules.InternetAccess)
                egress.Add(Internet(configured));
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

    /// <summary>
    ///     Every port of public IPv4 addresses. Policies are additive, so addresses the operator lists as destinations
    ///     are excluded here and open only to the providers that ask for them. IPv6 stays closed.
    /// </summary>
    private static V1NetworkPolicyEgressRule Internet(DeploymentTargetNetworkDestinationsDto configured) => new()
    {
        To =
        [
            new V1NetworkPolicyPeer
            {
                IpBlock = new V1IPBlock
                {
                    Cidr = AllIPv4,
                    Except = NonPublicRanges.Select(range => range.ToString())
                        .Concat(
                            configured.Entries
                                .Values
                                .OfType<DeploymentTargetCidrNetworkDestinationDto>()
                                .SelectMany(destination => destination.Cidrs)
                                .Where(cidr => IsPublicIPv4(IPNetwork.Parse(cidr)))
                                .Distinct(StringComparer.Ordinal)
                                .Order(StringComparer.Ordinal))
                        .ToList(),
                },
            },
        ],
    };

    private static bool IsPublicIPv4(IPNetwork network) =>
        network.BaseAddress.AddressFamily == AddressFamily.InterNetwork && !NonPublicRanges.Any(range =>
            range.PrefixLength <= network.PrefixLength && range.Contains(network.BaseAddress));

    private static V1NetworkPolicyEgressRule ToRule(
        DeploymentTargetNetworkDestinationDto destination,
        params string[] protocols) => destination switch
    {
        DeploymentTargetPodNetworkDestinationDto pod => new V1NetworkPolicyEgressRule
        {
            To =
            [
                new V1NetworkPolicyPeer
                {
                    NamespaceSelector = new V1LabelSelector
                    {
                        MatchLabels = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["kubernetes.io/metadata.name"] = pod.Namespace,
                        },
                    },
                    PodSelector = new V1LabelSelector
                    {
                        MatchLabels = new Dictionary<string, string>(pod.PodLabels, StringComparer.Ordinal),
                    },
                },
            ],
            Ports = Ports(pod.Ports, protocols),
        },
        DeploymentTargetCidrNetworkDestinationDto cidr => new V1NetworkPolicyEgressRule
        {
            To = cidr.Cidrs
                .Select(range => new V1NetworkPolicyPeer { IpBlock = new V1IPBlock { Cidr = range } })
                .ToList(),
            Ports = Ports(cidr.Ports, protocols),
        },
    };

    private static List<V1NetworkPolicyPort> Ports(IEnumerable<int> ports, string[] protocols) =>
        ports.SelectMany(port => protocols.Select(protocol => Port(protocol, port))).ToList();

    private static V1NetworkPolicyPort Port(string protocol, int port) => new() { Protocol = protocol, Port = port };
}
