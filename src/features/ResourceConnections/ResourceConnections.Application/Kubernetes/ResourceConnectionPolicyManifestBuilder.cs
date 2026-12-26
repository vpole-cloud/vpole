// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.ResourceConnections.Domain;

namespace Pole.Features.ResourceConnections.Application.Kubernetes;

public static class ResourceConnectionPolicyManifestBuilder
{
    public const string ConnectionLabel = PoleMetadataKeys.Prefix + "resource-connection-id";
    public const string DestinationRuntimeCellLabel = PoleMetadataKeys.Prefix + "destination-runtime-cell-id";
    public const string GenerationAnnotation = PoleMetadataKeys.Prefix + "resource-connection-generation";

    public static string PolicyName(string connectionId) => $"pole-connection-{connectionId}";

    public static string EgressPolicyName(string connectionId, string sourceDeploymentId) =>
        $"pole-connection-egress-{connectionId}-{sourceDeploymentId}";

    public static V1NetworkPolicy Build(ResourceConnection connection, ConnectionTargetSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(snapshot);
        return new V1NetworkPolicy
        {
            ApiVersion = "networking.k8s.io/v1",
            Kind = "NetworkPolicy",
            Metadata = new V1ObjectMeta
            {
                Name = PolicyName(connection.Id),
                NamespaceProperty = snapshot.DestinationNamespace,
                Labels = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [PoleMetadataKeys.TenantId] = connection.TenantId,
                    [ConnectionLabel] = connection.Id,
                    [PoleMetadataKeys.RuntimeCellId] = snapshot.DestinationRuntimeCellId,
                },
                Annotations = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [GenerationAnnotation] = connection.Generation.ToString(CultureInfo.InvariantCulture),
                },
            },
            Spec = new V1NetworkPolicySpec
            {
                PolicyTypes = ["Ingress"],
                PodSelector = new V1LabelSelector
                {
                    MatchLabels = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [PoleMetadataKeys.TenantId] = connection.TenantId,
                        [PoleMetadataKeys.RuntimeCellId] = snapshot.DestinationRuntimeCellId,
                        [PoleMetadataKeys.ResourceDeploymentId] = snapshot.DestinationResourceDeploymentId,
                    },
                },
                Ingress =
                [
                    new V1NetworkPolicyIngressRule
                    {
                        Ports =
                        [
                            new V1NetworkPolicyPort
                            {
                                Protocol = "TCP",
                                Port = snapshot.DestinationPort,
                            },
                        ],
                        FromProperty =
                        [
                            new V1NetworkPolicyPeer
                            {
                                NamespaceSelector = new V1LabelSelector
                                {
                                    MatchLabels = new Dictionary<string, string>(StringComparer.Ordinal)
                                    {
                                        [PoleMetadataKeys.TenantId] = connection.TenantId,
                                        [PoleMetadataKeys.RuntimeCellId] = snapshot.Source.RuntimeCellId,
                                    },
                                },
                                PodSelector = new V1LabelSelector
                                {
                                    MatchLabels = new Dictionary<string, string>(StringComparer.Ordinal)
                                    {
                                        [PoleMetadataKeys.TenantId] = connection.TenantId,
                                        [PoleMetadataKeys.ResourceDeploymentId] = snapshot.Source.ResourceDeploymentId,
                                    },
                                },
                            },
                        ],
                    },
                ],
            },
        };
    }

    /// <summary>
    ///     The policy that lets the source deployment reach this destination. NetworkPolicy filters both ends, so the
    ///     ingress policy alone does not open a connection.
    /// </summary>
    public static V1NetworkPolicy BuildEgress(ResourceConnection connection, ConnectionTargetSnapshot snapshot) => new()
    {
        ApiVersion = "networking.k8s.io/v1",
        Kind = "NetworkPolicy",
        Metadata = new V1ObjectMeta
        {
            Name = EgressPolicyName(connection.Id, snapshot.Source.ResourceDeploymentId),
            NamespaceProperty = snapshot.Source.Namespace,
            Labels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [PoleMetadataKeys.TenantId] = connection.TenantId,
                [ConnectionLabel] = connection.Id,
                [PoleMetadataKeys.RuntimeCellId] = snapshot.Source.RuntimeCellId,
                [DestinationRuntimeCellLabel] = snapshot.DestinationRuntimeCellId,
            },
            Annotations = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [GenerationAnnotation] = connection.Generation.ToString(CultureInfo.InvariantCulture),
            },
        },
        Spec = new V1NetworkPolicySpec
        {
            PolicyTypes = ["Egress"],
            PodSelector = new V1LabelSelector
            {
                MatchLabels = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [PoleMetadataKeys.TenantId] = connection.TenantId,
                    [PoleMetadataKeys.RuntimeCellId] = snapshot.Source.RuntimeCellId,
                    [PoleMetadataKeys.ResourceDeploymentId] = snapshot.Source.ResourceDeploymentId,
                },
            },
            Egress =
            [
                new V1NetworkPolicyEgressRule
                {
                    Ports = [new V1NetworkPolicyPort { Protocol = "TCP", Port = snapshot.DestinationPort }],
                    To =
                    [
                        new V1NetworkPolicyPeer
                        {
                            NamespaceSelector = new V1LabelSelector
                            {
                                MatchLabels = new Dictionary<string, string>(StringComparer.Ordinal)
                                {
                                    [PoleMetadataKeys.TenantId] = connection.TenantId,
                                    [PoleMetadataKeys.RuntimeCellId] = snapshot.DestinationRuntimeCellId,
                                },
                            },
                            PodSelector = new V1LabelSelector
                            {
                                MatchLabels = new Dictionary<string, string>(StringComparer.Ordinal)
                                {
                                    [PoleMetadataKeys.TenantId] = connection.TenantId,
                                    [PoleMetadataKeys.ResourceDeploymentId] = snapshot.DestinationResourceDeploymentId,
                                },
                            },
                        },
                    ],
                },
            ],
        },
    };

    /// <summary>Selects every egress policy that opens this connection to one destination runtime cell.</summary>
    public static string EgressSelector(string connectionId, ConnectionPolicyLocation location) =>
        $"{ConnectionLabel}={connectionId},{DestinationRuntimeCellLabel}={location.DestinationRuntimeCellId}";

    public static bool IsOwned(
        V1NetworkPolicy policy,
        string tenantId,
        string connectionId,
        ConnectionPolicyLocation location) => policy.Metadata?.Labels is { } labels &&
        HasLabel(labels, PoleMetadataKeys.TenantId, tenantId) && HasLabel(labels, ConnectionLabel, connectionId) &&
        HasLabel(labels, PoleMetadataKeys.RuntimeCellId, location.DestinationRuntimeCellId) &&
        policy.Metadata.NamespaceProperty == location.DestinationNamespace;

    /// <summary>
    ///     Whether this connection wrote the egress policy, for any destination: a moved destination replaces it.
    /// </summary>
    public static bool IsOwnedEgress(
        V1NetworkPolicy policy,
        string tenantId,
        string connectionId) => policy.Metadata?.Labels is { } labels &&
        HasLabel(labels, PoleMetadataKeys.TenantId, tenantId) && HasLabel(labels, ConnectionLabel, connectionId) &&
        labels.ContainsKey(DestinationRuntimeCellLabel) && policy.Metadata.Name?.StartsWith(
            EgressPolicyName(connectionId, ""),
            StringComparison.Ordinal) == true;

    public static bool MatchesDesired(V1NetworkPolicy current, V1NetworkPolicy desired)
    {
        if (current.Metadata?.Annotations is not { } annotations ||
            !annotations.TryGetValue(GenerationAnnotation, out var actualGeneration) ||
            actualGeneration != desired.Metadata.Annotations[GenerationAnnotation] ||
            !SameLabels(current.Metadata.Labels, desired.Metadata.Labels) ||
            current.Spec?.PolicyTypes?.SequenceEqual(desired.Spec.PolicyTypes) != true ||
            !SameLabels(current.Spec.PodSelector?.MatchLabels, desired.Spec.PodSelector.MatchLabels) ||
            !NoExpressions(current.Spec.PodSelector) || !AllowsOnlyPort(current, desired) ||
            Rules(current.Spec)[0].Peers is not { } peers || Rules(desired.Spec)[0].Peers is not { } desiredPeers ||
            peers.Count != desiredPeers.Count)
            return false;

        return peers.Zip(desiredPeers).All(pair => SamePeer(pair.First, pair.Second));
    }

    private static bool AllowsOnlyPort(V1NetworkPolicy current, V1NetworkPolicy desired) => current.Spec is not null &&
        Rules(current.Spec) is [{ Ports: { Count: 1 } ports }] && ports[0].Protocol == "TCP" &&
        ports[0].Port?.Value == Rules(desired.Spec)[0].Ports![0].Port.Value && ports[0].EndPort is null;

    /// <summary>
    ///     Whether the existing policy selects the same pods and already allows them the only peer of
    ///     <paramref name="desired" /> on the same port.
    /// </summary>
    public static bool AlreadyAllows(V1NetworkPolicy current, V1NetworkPolicy desired) =>
        AllowsOnlyPort(current, desired) &&
        SameLabels(current.Spec.PodSelector?.MatchLabels, desired.Spec.PodSelector.MatchLabels) &&
        NoExpressions(current.Spec.PodSelector) && Rules(desired.Spec) is [{ Peers: [var desiredPeer] }] &&
        Rules(current.Spec)[0].Peers?.Any(peer => SamePeer(peer, desiredPeer)) == true;

    private static bool SamePeer(V1NetworkPolicyPeer current, V1NetworkPolicyPeer desired) => current.IpBlock is null &&
        NoExpressions(current.NamespaceSelector) && NoExpressions(current.PodSelector) &&
        SameLabels(current.NamespaceSelector?.MatchLabels, desired.NamespaceSelector.MatchLabels) && SameLabels(
            current.PodSelector?.MatchLabels,
            desired.PodSelector.MatchLabels);

    private static ImmutableList<(IList<V1NetworkPolicyPort>? Ports, IList<V1NetworkPolicyPeer>? Peers)> Rules(
        V1NetworkPolicySpec spec) =>
    [
        .. (spec.Ingress ?? []).Select(rule => (rule.Ports, rule.FromProperty)),
        .. (spec.Egress ?? []).Select(rule => (rule.Ports, rule.To)),
    ];

    private static bool HasLabel(
        IDictionary<string, string> labels,
        string name,
        string value) => labels.TryGetValue(name, out var actual) &&
        string.Equals(actual, value, StringComparison.Ordinal);

    private static bool NoExpressions(V1LabelSelector? selector) => selector?.MatchExpressions is null or { Count: 0 };

    private static bool SameLabels(IDictionary<string, string>? current, IDictionary<string, string>? desired) =>
        current is not null && desired is not null && current.Count == desired.Count &&
        desired.All(pair => HasLabel(current, pair.Key, pair.Value));
}
