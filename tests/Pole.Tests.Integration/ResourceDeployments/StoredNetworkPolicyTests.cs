// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

/// <summary>The cases of the comparison that the tests of its callers cannot produce.</summary>
public sealed class StoredNetworkPolicyTests
{
    [Fact]
    public void ServerOwnedMetadataAndDroppedEmptyValues_AreNotADifference()
    {
        var desired = Desired();
        desired.Metadata.Annotations = new Dictionary<string, string>();
        var stored = Document();
        var metadata = stored["metadata"]!;
        metadata["uid"] = "uid";
        metadata["resourceVersion"] = "7";
        metadata["generation"] = 3;
        metadata["creationTimestamp"] = "2026-09-27T10:00:00Z";
        metadata["selfLink"] = "/apis/networking.k8s.io/v1/namespaces/cell/networkpolicies/policy";
        metadata["managedFields"] = new JsonArray(new JsonObject { ["manager"] = "vpole" });
        stored["spec"]!.AsObject().Remove("ingress");
        stored["spec"]!.AsObject().Remove("egress");

        Assert.True(new StoredNetworkPolicy(stored).Matches(desired));
    }

    [Fact]
    public void PendingDeletion_IsADifference()
    {
        var stored = Document();
        stored["metadata"]!["deletionTimestamp"] = "2026-09-27T10:00:00Z";

        Assert.False(new StoredNetworkPolicy(stored).Matches(Desired()));
    }

    [Theory]
    [InlineData("metadata")]
    [InlineData("spec")]
    public void MissingPart_IsADifference(string part)
    {
        var stored = Document();
        stored.Remove(part);

        Assert.False(new StoredNetworkPolicy(stored).Matches(Desired()));
    }

    private static JsonObject Document() => JsonNode.Parse(KubernetesJson.Serialize(Desired()))!.AsObject();

    private static V1NetworkPolicy Desired() => new()
    {
        ApiVersion = "networking.k8s.io/v1",
        Kind = "NetworkPolicy",
        Metadata = new V1ObjectMeta
        {
            Name = "policy",
            NamespaceProperty = "cell",
            Labels = new Dictionary<string, string> { ["example.com/owner"] = "one" },
        },
        Spec = new V1NetworkPolicySpec
        {
            PodSelector = new V1LabelSelector(),
            PolicyTypes = ["Ingress", "Egress"],
            Ingress = [],
            Egress = [],
        },
    };
}
