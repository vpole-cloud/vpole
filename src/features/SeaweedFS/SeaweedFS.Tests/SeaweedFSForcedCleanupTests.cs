// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using k8s;
using Pole.Features.SeaweedFS.Application.Kubernetes;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class SeaweedFSForcedCleanupTests
{
    private static readonly Dictionary<string, string> Ownership = new() { ["pole.io/resource-id"] = "instance" };

    [Fact]
    public async Task Forced_delete_clears_finalizers_that_the_operator_cannot_complete()
    {
        using var api = new FinalizerApi();
        using var client = new Kubernetes(new KubernetesClientConfiguration { Host = "http://kubernetes.test" }, api);
        var objects = new SeaweedFSCustomObjects(client, "cell", Ownership, 1);

        Assert.False(await objects.DeleteAsync(SeaweedFSObjectKind.Bucket, "bucket", CancellationToken.None));
        Assert.False(await objects.DeleteAsync(SeaweedFSObjectKind.Bucket, "bucket", CancellationToken.None));
        Assert.Equal(0, api.Patches);

        Assert.False(await objects.ForceDeleteAsync(SeaweedFSObjectKind.Bucket, "bucket", CancellationToken.None));
        Assert.Equal(1, api.Patches);
        Assert.True(await objects.ForceDeleteAsync(SeaweedFSObjectKind.Bucket, "bucket", CancellationToken.None));
    }

    private sealed class FinalizerApi : DelegatingHandler
    {
        private JsonObject? _resource = new()
        {
            ["metadata"] = new JsonObject
            {
                ["name"] = "bucket",
                ["uid"] = "uid",
                ["resourceVersion"] = "7",
                ["labels"] = new JsonObject { ["pole.io/resource-id"] = "instance" },
                ["finalizers"] = new JsonArray("seaweed.seaweedfs.com/bucket"),
            },
        };

        public int Patches { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
                return _resource is null ? Response(request, HttpStatusCode.NotFound, new JsonObject())
                    : Response(request, HttpStatusCode.OK, _resource);
            if (request.Method == HttpMethod.Delete)
            {
                _resource!["metadata"]!["deletionTimestamp"] = "2026-11-28T00:00:00Z";
                return Response(request, HttpStatusCode.OK, _resource);
            }

            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Equal("application/merge-patch+json", request.Content!.Headers.ContentType!.MediaType);
            var patch = JsonNode.Parse(await request.Content.ReadAsStringAsync(ct))!;
            Assert.Empty(patch["metadata"]!["finalizers"]!.AsArray());
            Assert.Equal("7", (string?)patch["metadata"]!["resourceVersion"]);
            Patches++;
            var removed = _resource!;
            _resource = null;
            return Response(request, HttpStatusCode.OK, removed);
        }

        private static HttpResponseMessage Response(
            HttpRequestMessage request,
            HttpStatusCode code,
            JsonObject document) => new(code)
        {
            RequestMessage = request,
            Content = new StringContent(document.ToJsonString(), Encoding.UTF8, "application/json")
        };
    }
}
