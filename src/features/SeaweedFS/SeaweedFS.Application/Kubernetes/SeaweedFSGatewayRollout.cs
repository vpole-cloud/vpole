// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Kubernetes;

/// <summary>
///     Lets a changed S3 gateway replace its pods when only as many nodes as gateways are usable.
/// </summary>
/// <remarks>
///     The operator sets no rollout strategy, so Kubernetes starts a fourth pod before it stops one of three. The required
///     anti-affinity then needs a fourth node, and without one the change never arrives. The operator has no setting for
///     the strategy, but it keeps the one that it finds on the Deployment.
/// </remarks>
internal static class SeaweedFSGatewayRollout
{
    /// <summary>Call it before a change of the instance. A gateway that does not exist yet has nothing to replace.</summary>
    public static async Task ReplaceInPlaceAsync(
        IKubernetes client,
        SeaweedFSClusterManifestOptions options,
        CancellationToken ct)
    {
        if (options.Mode != SeaweedFSMode.Replicated)
            return;

        var name = $"{options.Name}-s3";
        V1Deployment gateway;
        try
        {
            gateway = await client.AppsV1.ReadNamespacedDeploymentAsync(name, options.Namespace, cancellationToken: ct);
        }
        catch (HttpOperationException error) when (error.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        // The operator labels its Deployment for itself; the identity of the instance is on the pods.
        var labels = gateway.Spec.Template.Metadata?.Labels;
        if (options.Identity
            .ToDictionary()
            .Any(label => labels is null || !labels.TryGetValue(label.Key, out var value) || value != label.Value))
            throw new InvalidOperationException("SeaweedFS Kubernetes object ownership changed.");

        var current = gateway.Spec.Strategy?.RollingUpdate;
        if (current?.MaxSurge?.Value == "0" && current.MaxUnavailable?.Value == "1")
            return;

        await client.AppsV1.PatchNamespacedDeploymentAsync(
            new V1Patch(
                new
                {
                    metadata = new { uid = gateway.Metadata.Uid },
                    spec = new
                    {
                        strategy = new
                        {
                            type = "RollingUpdate",
                            rollingUpdate = new { maxSurge = 0, maxUnavailable = 1 },
                        },
                    },
                },
                V1Patch.PatchType.MergePatch),
            name,
            options.Namespace,
            cancellationToken: ct);
    }
}
