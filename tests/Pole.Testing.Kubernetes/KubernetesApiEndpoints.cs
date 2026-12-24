// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using k8s;

namespace Pole.Testing.Kubernetes;

/// <summary>
/// The addresses behind the <c>kubernetes</c> Service, which NetworkPolicy sees instead of the Service address.
/// </summary>
public sealed record KubernetesApiEndpoints(
    ImmutableList<string> Cidrs,
    int Port
)
{
    public static async Task<KubernetesApiEndpoints> ReadAsync(
        IKubernetes kubernetes,
        CancellationToken cancellationToken = default)
    {
        var slices = await kubernetes.DiscoveryV1.ListNamespacedEndpointSliceAsync(
            "default",
            labelSelector: "kubernetes.io/service-name=kubernetes",
            cancellationToken: cancellationToken);
        var slice = slices.Items.Single(item => item.AddressType == "IPv4");
        return new KubernetesApiEndpoints(
            [.. slice.Endpoints.SelectMany(endpoint => endpoint.Addresses).Select(address => $"{address}/32")],
            slice.Ports.Single().Port!.Value);
    }
}
