// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using k8s.Models;
using Pole.Features.ResourceConnections.Domain;

namespace Pole.Features.ResourceConnections.Application.Kubernetes;

public static class ResourceConnectionPolicyManifestBuilder
{
    public const string TenantLabel = "pole.io/tenant-id";
    public const string RuntimeCellLabel = "pole.io/runtime-cell-id";
    public const string DeploymentLabel = "pole.io/resource-deployment-id";
    public const string ConnectionLabel = "pole.io/resource-connection-id";
    public const string DestinationRuntimeCellLabel = "pole.io/destination-runtime-cell-id";
    public const string GenerationAnnotation = "pole.io/resource-connection-generation";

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
                    [TenantLabel] = connection.TenantId,
                    [ConnectionLabel] = connection.Id,
                    [RuntimeCellLabel] = snapshot.DestinationRuntimeCellId,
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
                        [TenantLabel] = connection.TenantId,
                        [RuntimeCellLabel] = snapshot.DestinationRuntimeCellId,
                        [DeploymentLabel] = snapshot.DestinationResourceDeploymentId,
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
                        FromProperty = snapshot.Sources
                            .Select(source => new V1NetworkPolicyPeer
                            {
                                NamespaceSelector = new V1LabelSelector
                                {
                                    MatchLabels = new Dictionary<string, string>(StringComparer.Ordinal)
                                    {
                                        [TenantLabel] = connection.TenantId,
                                        [RuntimeCellLabel] = source.RuntimeCellId,
                                    },
                                },
                                PodSelector = new V1LabelSelector
                                {
                                    MatchLabels = new Dictionary<string, string>(StringComparer.Ordinal)
                                    {
                                        [TenantLabel] = connection.TenantId,
                                        [DeploymentLabel] = source.ResourceDeploymentId,
                                    },
                                },
                            })
                            .ToList(),
                    },
                ],
            },
        };
    }

    /// <summary>
    ///     The policies that let each source deployment reach this destination. NetworkPolicy filters both ends, so
    ///     the ingress policy alone does not open a connection.
    /// </summary>
    public static ImmutableList<V1NetworkPolicy> BuildEgress(
        ResourceConnection connection,
        ConnectionTargetSnapshot snapshot) =>
        [.. snapshot.Sources.Select(source => BuildEgress(connection, snapshot, source))];

    private static V1NetworkPolicy BuildEgress(
        ResourceConnection connection,
        ConnectionTargetSnapshot snapshot,
        ConnectionSourcePlacement source) => new()
    {
        ApiVersion = "networking.k8s.io/v1",
        Kind = "NetworkPolicy",
        Metadata = new V1ObjectMeta
        {
            Name = EgressPolicyName(connection.Id, source.ResourceDeploymentId),
            NamespaceProperty = source.Namespace,
            Labels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TenantLabel] = connection.TenantId,
                [ConnectionLabel] = connection.Id,
                [RuntimeCellLabel] = source.RuntimeCellId,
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
                    [TenantLabel] = connection.TenantId,
                    [RuntimeCellLabel] = source.RuntimeCellId,
                    [DeploymentLabel] = source.ResourceDeploymentId,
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
                                    [TenantLabel] = connection.TenantId,
                                    [RuntimeCellLabel] = snapshot.DestinationRuntimeCellId,
                                },
                            },
                            PodSelector = new V1LabelSelector
                            {
                                MatchLabels = new Dictionary<string, string>(StringComparer.Ordinal)
                                {
                                    [TenantLabel] = connection.TenantId,
                                    [DeploymentLabel] = snapshot.DestinationResourceDeploymentId,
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
        HasLabel(labels, TenantLabel, tenantId) && HasLabel(labels, ConnectionLabel, connectionId) &&
        HasLabel(labels, RuntimeCellLabel, location.DestinationRuntimeCellId) &&
        policy.Metadata.NamespaceProperty == location.DestinationNamespace;

    /// <summary>
    ///     Whether this connection wrote the egress policy, for any destination: a moved destination replaces it.
    /// </summary>
    public static bool IsOwnedEgress(V1NetworkPolicy policy, string tenantId, string connectionId) =>
        policy.Metadata?.Labels is { } labels && HasLabel(labels, TenantLabel, tenantId) &&
        HasLabel(labels, ConnectionLabel, connectionId) && labels.ContainsKey(DestinationRuntimeCellLabel) &&
        policy.Metadata.Name?.StartsWith(EgressPolicyName(connectionId, ""), StringComparison.Ordinal) == true;

    public static bool MatchesDesired(V1NetworkPolicy current, V1NetworkPolicy desired)
    {
        if (current.Metadata?.Annotations is not { } annotations ||
            !annotations.TryGetValue(GenerationAnnotation, out var actualGeneration) ||
            actualGeneration != desired.Metadata.Annotations[GenerationAnnotation] ||
            !SameLabels(current.Metadata.Labels, desired.Metadata.Labels) || current.Spec is null ||
            current.Spec.PolicyTypes?.SequenceEqual(desired.Spec.PolicyTypes) != true ||
            !SameLabels(current.Spec.PodSelector?.MatchLabels, desired.Spec.PodSelector.MatchLabels) ||
            !NoExpressions(current.Spec.PodSelector) || Rules(current.Spec) is not [var rule] ||
            Rules(desired.Spec) is not [var desiredRule] || rule.Ports is not { Count: 1 } ports ||
            ports[0].Protocol != "TCP" || ports[0].Port?.Value != desiredRule.Ports![0].Port.Value ||
            ports[0].EndPort is not null || rule.Peers is not { } peers || peers.Count != desiredRule.Peers!.Count)
            return false;

        return peers.Zip(desiredRule.Peers)
            .All(pair => pair.First.IpBlock is null && NoExpressions(pair.First.NamespaceSelector) &&
                NoExpressions(pair.First.PodSelector) &&
                SameLabels(pair.First.NamespaceSelector?.MatchLabels, pair.Second.NamespaceSelector.MatchLabels) &&
                SameLabels(pair.First.PodSelector?.MatchLabels, pair.Second.PodSelector.MatchLabels));
    }

    private static ImmutableList<(IList<V1NetworkPolicyPort>? Ports, IList<V1NetworkPolicyPeer>? Peers)> Rules(
        V1NetworkPolicySpec spec) =>
    [
        .. (spec.Ingress ?? []).Select(rule => (rule.Ports, rule.FromProperty)),
        .. (spec.Egress ?? []).Select(rule => (rule.Ports, rule.To)),
    ];

    private static bool HasLabel(IDictionary<string, string> labels, string name, string value) =>
        labels.TryGetValue(name, out var actual) && string.Equals(actual, value, StringComparison.Ordinal);

    private static bool NoExpressions(V1LabelSelector? selector) => selector?.MatchExpressions is null or { Count: 0 };

    private static bool SameLabels(IDictionary<string, string>? current, IDictionary<string, string>? desired) =>
        current is not null && desired is not null && current.Count == desired.Count &&
        desired.All(pair => HasLabel(current, pair.Key, pair.Value));
}
