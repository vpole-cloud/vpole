// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Nodes;
using Pole.Features.SeaweedFS.Application.Kubernetes;
using Pole.Testing.Kubernetes;
using Xunit;
using static Pole.Features.SeaweedFS.Tests.Infrastructure.SeaweedFSKubernetesScenario;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class SeaweedFSForcedCleanupTests
{
    private static readonly Dictionary<string, string> Ownership = new() { ["vpole.cloud/resource-id"] = "instance" };

    [Fact]
    public async Task Forced_delete_clears_finalizers_that_the_operator_cannot_complete()
    {
        var api = RegisterOperators(new FakeKubernetesApi().AddNamespace(Namespace));
        api.Seed(
            new JsonObject
            {
                ["apiVersion"] = SeaweedApi,
                ["kind"] = "Bucket",
                ["metadata"] = new JsonObject
                {
                    ["name"] = "bucket",
                    ["namespace"] = Namespace,
                    ["labels"] = new JsonObject { ["vpole.cloud/resource-id"] = "instance" },
                    ["finalizers"] = new JsonArray(OperatorFinalizer),
                },
            });
        using var client = api.CreateClient();
        var objects = new SeaweedFSCustomObjects(client, Namespace, Ownership, 1);

        Assert.False(await objects.DeleteAsync(SeaweedFSObjectKind.Bucket, "bucket", CancellationToken.None));
        Assert.False(await objects.DeleteAsync(SeaweedFSObjectKind.Bucket, "bucket", CancellationToken.None));
        Assert.NotNull(api.Get(SeaweedApi, "buckets", Namespace, "bucket")!["metadata"]!["deletionTimestamp"]);
        Assert.Single(api.Requests, request => request.Verb == "delete");
        Assert.DoesNotContain(api.Requests, request => request.Verb == "patch");

        Assert.False(await objects.ForceDeleteAsync(SeaweedFSObjectKind.Bucket, "bucket", CancellationToken.None));
        var patch = Assert.Single(api.Requests, request => request.Verb == "patch");
        Assert.Equal("application/merge-patch+json", patch.ContentType);
        Assert.Empty(patch.Json!["metadata"]!["finalizers"]!.AsArray());
        Assert.NotNull(patch.Json!["metadata"]!["resourceVersion"]);
        Assert.Null(api.Get(SeaweedApi, "buckets", Namespace, "bucket"));
        Assert.True(await objects.ForceDeleteAsync(SeaweedFSObjectKind.Bucket, "bucket", CancellationToken.None));
    }
}
