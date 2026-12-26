// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;

namespace Pole.Features.Core.Kubernetes;

/// <summary>
///     A network policy as the API server returned it. The typed model silently drops fields that it does not know, so
///     the comparison uses the original document.
/// </summary>
public sealed class StoredNetworkPolicy(
    JsonObject document
)
{
    private static readonly string[] ServerOwnedMetadata =
    [
        "name", "namespace", "uid", "resourceVersion", "generation", "creationTimestamp", "managedFields", "selfLink",
    ];

    public V1NetworkPolicy Policy { get; } = KubernetesJson.Deserialize<V1NetworkPolicy>(document.ToJsonString());

    /// <summary>Reads the policy from the same address and with the same errors as the typed client.</summary>
    /// <exception cref="JsonException">The answer is not a JSON object.</exception>
    public static async Task<StoredNetworkPolicy> ReadAsync(
        IKubernetes kubernetes,
        string name,
        string kubernetesNamespace,
        CancellationToken cancellationToken)
    {
        var document = await kubernetes.CustomObjects.GetNamespacedCustomObjectAsync<JsonObject?>(
            V1NetworkPolicy.KubeGroup,
            V1NetworkPolicy.KubeApiVersion,
            kubernetesNamespace,
            V1NetworkPolicy.KubePluralName,
            name,
            cancellationToken: cancellationToken);
        return new StoredNetworkPolicy(
            document ?? throw new JsonException("The Kubernetes API returned no network policy."));
    }

    /// <summary>
    ///     Whether the policy needs no write. Any difference counts, also one in an unknown field or one that would not
    ///     open traffic. Only empty labels, annotations and top-level rule lists equal missing ones, because the API
    ///     server drops them.
    /// </summary>
    public bool Matches(V1NetworkPolicy desired) => JsonNode.DeepEquals(
        Comparable(document),
        Comparable(JsonNode.Parse(KubernetesJson.Serialize(desired))!.AsObject()));

    private static JsonObject Comparable(JsonObject policy)
    {
        var comparable = policy.DeepClone().AsObject();
        if (comparable["metadata"] is JsonObject metadata)
        {
            foreach (var field in ServerOwnedMetadata)
                metadata.Remove(field);
            RemoveEmpty(metadata, "labels");
            RemoveEmpty(metadata, "annotations");
        }

        if (comparable["spec"] is JsonObject spec)
        {
            RemoveEmpty(spec, "ingress");
            RemoveEmpty(spec, "egress");
        }

        return comparable;
    }

    private static void RemoveEmpty(JsonObject parent, string field)
    {
        if (parent[field] is JsonArray { Count: 0 } or JsonObject { Count: 0 })
            parent.Remove(field);
    }
}
