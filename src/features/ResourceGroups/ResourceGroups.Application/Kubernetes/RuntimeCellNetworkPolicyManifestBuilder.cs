// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using k8s.Models;
using Pole.Features.ResourceGroups.Domain;

namespace Pole.Features.ResourceGroups.Application.Kubernetes;

/// <summary>The first policies installed in every runtime cell, before the cell becomes ready.</summary>
public static class RuntimeCellNetworkPolicyManifestBuilder
{
    public const string Name = "pole-default-deny-ingress";
    public const string EgressName = "pole-default-deny-egress";

    /// <summary>Denies all traffic to and from the cell's pods, except lookups in the cluster DNS.</summary>
    public static ImmutableList<V1NetworkPolicy> Build(RuntimeCell runtimeCell) =>
    [
        Policy(
            runtimeCell,
            Name,
            new V1NetworkPolicySpec { PodSelector = new V1LabelSelector(), PolicyTypes = ["Ingress"], Ingress = [] }),
        Policy(
            runtimeCell,
            EgressName,
            new V1NetworkPolicySpec
            {
                PodSelector = new V1LabelSelector(),
                PolicyTypes = ["Egress"],
                Egress =
                [
                    new V1NetworkPolicyEgressRule
                    {
                        Ports =
                        [
                            new V1NetworkPolicyPort { Protocol = "UDP", Port = 53 },
                            new V1NetworkPolicyPort { Protocol = "TCP", Port = 53 },
                        ],
                        To =
                        [
                            new V1NetworkPolicyPeer
                            {
                                NamespaceSelector = Selector("kubernetes.io/metadata.name", "kube-system"),
                                PodSelector = Selector("k8s-app", "kube-dns"),
                            },
                        ],
                    },
                ],
            }),
    ];

    private static V1NetworkPolicy Policy(
        RuntimeCell runtimeCell,
        string name,
        V1NetworkPolicySpec spec) => new()
    {
        ApiVersion = "networking.k8s.io/v1",
        Kind = "NetworkPolicy",
        Metadata = new V1ObjectMeta
        {
            Name = name,
            NamespaceProperty = runtimeCell.KubernetesNamespace,
            Labels = RuntimeCellNamespaceManifestBuilder.ExpectedOwnershipLabels(runtimeCell),
        },
        Spec = spec,
    };

    private static V1LabelSelector Selector(string name, string value) => new()
    {
        MatchLabels = new Dictionary<string, string>(StringComparer.Ordinal) { [name] = value },
    };
}
