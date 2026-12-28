// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net;
using k8s.Models;
using Pole.Features.DeploymentTargets.Contracts;

namespace Pole.Features.Telemetry.Runtime;

/// <summary>Tenants choose the addresses that the exporter calls, so only these rules keep it out of the cluster.</summary>
internal static class TelemetryExporterNetworkPolicy
{
    /// <summary>
    ///     Destinations of the cluster settings that begin with this are open to the exporter, and so to the telemetry
    ///     destinations of every tenant.
    /// </summary>
    public const string AllowedDestinationPrefix = "telemetry-endpoint/";

    /// <param name="settings">Settings of the exporter.</param>
    /// <param name="collectorNamespace">Where the agent and the receiver run.</param>
    /// <param name="configured">The destinations of the cluster settings.</param>
    public static V1NetworkPolicy Build(
        TelemetryExporterSettings settings,
        string collectorNamespace,
        DeploymentTargetNetworkDestinationsDto configured) => new()
    {
        ApiVersion = "networking.k8s.io/v1",
        Kind = "NetworkPolicy",
        Metadata = TelemetryExporterManifest.Metadata(settings, TelemetryExporterManifest.Name),
        Spec = new V1NetworkPolicySpec
        {
            // Every pod of the namespace, also one that somebody else starts there.
            PodSelector = new V1LabelSelector(),
            PolicyTypes = ["Ingress", "Egress"],
            Ingress =
            [
                new V1NetworkPolicyIngressRule
                {
                    FromProperty = [new V1NetworkPolicyPeer { NamespaceSelector = Namespace(collectorNamespace) }],
                    Ports = [Port("TCP", TelemetryExporterConfiguration.OtlpPort)],
                },
            ],
            Egress =
            [
                // Only UDP: with TCP a destination could be the DNS server itself.
                new V1NetworkPolicyEgressRule
                {
                    To =
                    [
                        new V1NetworkPolicyPeer
                        {
                            NamespaceSelector = Namespace("kube-system"),
                            PodSelector = new V1LabelSelector
                            {
                                MatchLabels = new Dictionary<string, string> { ["k8s-app"] = "kube-dns" },
                            },
                        },
                    ],
                    Ports = [Port("UDP", 53)],
                },
                .. configured.Get(DeploymentTargetNetworkDestinationsDto.ClusterDnsName) is { } dns
                    ? (V1NetworkPolicyEgressRule[])[DeploymentTargetEgressRules.To(dns, "UDP")]
                    : [],
                .. configured.Entries
                    .Where(entry => entry.Key.StartsWith(AllowedDestinationPrefix, StringComparison.Ordinal))
                    .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => DeploymentTargetEgressRules.To(entry.Value, "TCP")),
                DeploymentTargetEgressRules.PublicIPv4(configured),
            ],
        },
    };

    /// <summary>
    ///     Whether <paramref name="policy" /> certainly refuses TCP to the address. A rule for pods with the same port makes
    ///     it uncertain, because the address can be a Service in front of them.
    /// </summary>
    public static bool Closes(
        V1NetworkPolicy policy,
        IPAddress address,
        int port)
    {
        var target = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return !policy.Spec.Egress.Any(rule =>
            (rule.Ports is null || rule.Ports.Any(allowed =>
                allowed.Protocol == "TCP" && allowed.Port.Value == port.ToString(CultureInfo.InvariantCulture))) &&
            rule.To.Any(peer => peer.IpBlock is not { } block || (IPNetwork.Parse(block.Cidr).Contains(target) &&
                block.Except?.Any(except => IPNetwork.Parse(except).Contains(target)) != true)));
    }

    private static V1LabelSelector Namespace(string name) => new()
    {
        MatchLabels = new Dictionary<string, string> { ["kubernetes.io/metadata.name"] = name },
    };

    private static V1NetworkPolicyPort Port(string protocol, int port) => new() { Protocol = protocol, Port = port };
}
