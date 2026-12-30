// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using k8s.Models;

namespace Pole.Features.DeploymentTargets.Contracts;

/// <summary>Egress rules of a NetworkPolicy, built from the destinations that the operator has configured.</summary>
public static class DeploymentTargetEgressRules
{
    private const string AllIPv4 = "0.0.0.0/0";

    // The IPv4 blocks that IANA registers as not globally reachable, multicast and reserved addresses,
    // and platform endpoints outside these blocks.
    internal static readonly IPNetwork[] NonPublicRanges =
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

    /// <summary>
    ///     Every port of public IPv4 addresses. Policies are additive, so addresses the operator lists as destinations
    ///     are excluded here and open only where a rule asks for them. IPv6 stays closed.
    /// </summary>
    /// <param name="configured">The destinations that the operator has listed.</param>
    /// <param name="closed">Further addresses that stay closed; private ones and IPv6 are closed anyway.</param>
    public static V1NetworkPolicyEgressRule PublicIPv4(
        DeploymentTargetNetworkDestinationsDto configured,
        params IEnumerable<IPAddress> closed)
    {
        var listed = configured.Entries
            .Values
            .OfType<DeploymentTargetCidrNetworkDestinationDto>()
            .SelectMany(destination => destination.Cidrs)
            .Select(IPNetwork.Parse)
            .Where(IsPublicIPv4)
            .ToArray();
        var excluded = closed.Where(address => address.AddressFamily == AddressFamily.InterNetwork)
            .Select(address => new IPNetwork(address, prefixLength: 32))
            .Where(network => IsPublicIPv4(network) && !listed.Any(range => Covers(range, network)))
            .Concat(listed)
            .Select(range => range.ToString())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        return new V1NetworkPolicyEgressRule
        {
            To =
            [
                new V1NetworkPolicyPeer
                {
                    IpBlock = new V1IPBlock
                    {
                        Cidr = AllIPv4,
                        Except = NonPublicRanges.Select(range => range.ToString()).Concat(excluded).ToList(),
                    },
                },
            ],
        };
    }

    private static bool IsPublicIPv4(IPNetwork network) =>
        network.BaseAddress.AddressFamily == AddressFamily.InterNetwork &&
        !NonPublicRanges.Any(range => Covers(range, network));

    private static bool Covers(IPNetwork range, IPNetwork network) =>
        range.PrefixLength <= network.PrefixLength && range.Contains(network.BaseAddress);

    public static V1NetworkPolicyEgressRule To(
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
