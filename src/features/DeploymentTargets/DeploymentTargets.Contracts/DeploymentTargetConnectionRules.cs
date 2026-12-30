// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;

namespace Pole.Features.DeploymentTargets.Contracts;

/// <summary>Which addresses vPole itself connects to when the settings of a tenant name the host.</summary>
public static class DeploymentTargetConnectionRules
{
    // The server itself, its link and groups of hosts. NAT64 addresses are here because they carry any IPv4 address.
    private static readonly IPNetwork[] NeverAllowedRanges =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("255.255.255.255/32"),
        IPNetwork.Parse("::/96"),
        IPNetwork.Parse("64:ff9b::/96"),
        IPNetwork.Parse("64:ff9b:1::/48"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("ff00::/8"),
    ];

    private static readonly IPNetwork GlobalUnicastIPv6 = IPNetwork.Parse("2000::/3");

    // Protocol assignments with Teredo, documentation and 6to4.
    private static readonly IPNetwork[] NonPublicIPv6Ranges =
    [
        IPNetwork.Parse("2001::/23"),
        IPNetwork.Parse("2001:db8::/32"),
        IPNetwork.Parse("2002::/16"),
        IPNetwork.Parse("3fff::/20"),
    ];

    /// <summary>
    ///     Whether vPole connects to the address: it is public, or <paramref name="listed" /> has it together with the port.
    ///     The operator lists pods by their labels, which say nothing about an address, so only a CIDR destination counts.
    /// </summary>
    public static bool Allows(
        IPAddress address,
        int port,
        DeploymentTargetNetworkDestinationDto? listed)
    {
        var target = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return !Contains(NeverAllowedRanges, target) && (IsPublic(target) ||
            (listed is DeploymentTargetCidrNetworkDestinationDto cidr && cidr.Ports.Contains(port) &&
                Contains(cidr.Cidrs.Select(IPNetwork.Parse), target)));
    }

    private static bool IsPublic(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork
        ? !Contains(DeploymentTargetEgressRules.NonPublicRanges, address)
        : GlobalUnicastIPv6.Contains(address) && !Contains(NonPublicIPv6Ranges, address);

    private static bool Contains(IEnumerable<IPNetwork> ranges, IPAddress address) =>
        ranges.Any(range => range.Contains(address));
}
