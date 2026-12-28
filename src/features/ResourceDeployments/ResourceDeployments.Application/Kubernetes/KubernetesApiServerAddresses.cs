// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using k8s;

namespace Pole.Features.ResourceDeployments.Application.Kubernetes;

/// <summary>
///     The addresses behind the <c>kubernetes</c> Service. NetworkPolicy sees them instead of the Service address.
/// </summary>
internal static class KubernetesApiServerAddresses
{
    /// <returns>Addresses of both families; empty when the cluster publishes none.</returns>
    public static async Task<IReadOnlyCollection<IPAddress>> ReadAsync(
        IKubernetes kubernetes,
        CancellationToken cancellationToken)
    {
        var slices = await kubernetes.DiscoveryV1.ListNamespacedEndpointSliceAsync(
            "default",
            labelSelector: "kubernetes.io/service-name=kubernetes",
            cancellationToken: cancellationToken);
        return
        [
            .. slices.Items
                .Where(slice => slice.AddressType is "IPv4" or "IPv6")
                .SelectMany(slice => slice.Endpoints ?? [])
                .SelectMany(endpoint => endpoint.Addresses ?? [])
                .Select(IPAddress.Parse),
        ];
    }
}
