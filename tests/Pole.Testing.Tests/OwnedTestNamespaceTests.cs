// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using Xunit;

namespace Pole.Testing.Tests;

public sealed class OwnedTestNamespaceTests
{
    private const string Name = "pole-worktree-run-k8s-abcdef";
    private const string Uid = "namespace-uid";
    private static readonly TestRunIdentity Identity = new("worktree", "run");

    [Fact]
    public async Task Owned_namespace_is_deleted_with_uid_precondition_then_pods_are_expedited_before_waiting()
    {
        var api = new NamespaceApi(Owned(), readsUntilGone: 2);
        using var client = Client(api);

        await OwnedTestNamespace.DeleteAsync(client, Name, Uid, Identity, "on target 'default'", TimeSpan.FromSeconds(30));

        Assert.Equal(
            [
                $"GET /api/v1/namespaces/{Name}",
                $"DELETE /api/v1/namespaces/{Name}",
                $"DELETE /api/v1/namespaces/{Name}/pods",
                $"GET /api/v1/namespaces/{Name}",
                $"GET /api/v1/namespaces/{Name}",
            ],
            api.Requests.Select(request => request.Line));
        Assert.Equal(Uid, api.Requests[1].Body!["preconditions"]!["uid"]!.GetValue<string>());
        Assert.Equal(0, api.Requests[2].Body!["gracePeriodSeconds"]!.GetValue<int>());
        Assert.Contains("gracePeriodSeconds=0", api.Requests[2].Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Requesting_deletion_does_not_wait_for_the_namespace_to_disappear()
    {
        var api = new NamespaceApi(Owned(), readsUntilGone: int.MaxValue);
        using var client = Client(api);

        Assert.True(await OwnedTestNamespace.RequestDeletionAsync(client, Name, Uid, Identity, "on target 'default'"));

        Assert.Equal(
            [
                $"GET /api/v1/namespaces/{Name}",
                $"DELETE /api/v1/namespaces/{Name}",
                $"DELETE /api/v1/namespaces/{Name}/pods",
            ],
            api.Requests.Select(request => request.Line));
    }

    [Theory]
    [InlineData("other-uid", TestRunIdentity.OwnerLabel, TestRunIdentity.Owner)]
    [InlineData(Uid, TestRunIdentity.OwnerLabel, "someone-else")]
    [InlineData(Uid, TestRunIdentity.WorktreeLabel, "other-worktree")]
    [InlineData(Uid, TestRunIdentity.RunLabel, "other-run")]
    public async Task Namespace_with_changed_uid_or_ownership_is_refused_without_any_deletion(
        string uid,
        string label,
        string value)
    {
        var existing = Owned();
        existing.Metadata.Uid = uid;
        existing.Metadata.Labels[label] = value;
        var api = new NamespaceApi(existing, readsUntilGone: 0);
        using var client = Client(api);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => OwnedTestNamespace.DeleteAsync(
            client,
            Name,
            Uid,
            Identity,
            "on target 'default'",
            TimeSpan.FromSeconds(30)));

        Assert.Contains("Refusing to delete namespace", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(api.Requests, request => request.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task Missing_namespace_needs_no_cleanup()
    {
        var api = new NamespaceApi(existing: null, readsUntilGone: 0);
        using var client = Client(api);

        await OwnedTestNamespace.DeleteAsync(client, Name, Uid, Identity, "on target 'default'", TimeSpan.FromSeconds(30));

        Assert.Equal([$"GET /api/v1/namespaces/{Name}"], api.Requests.Select(request => request.Line));
    }

    [Fact]
    public async Task Namespace_that_never_disappears_times_out_with_its_location()
    {
        var api = new NamespaceApi(Owned(), readsUntilGone: int.MaxValue);
        using var client = Client(api);

        var error = await Assert.ThrowsAsync<TimeoutException>(() => OwnedTestNamespace.DeleteAsync(
            client,
            Name,
            Uid,
            Identity,
            "on target 'default'",
            TimeSpan.FromSeconds(2)));

        Assert.Contains($"'{Name}' on target 'default' was not deleted within 2 seconds", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Requested_deletion_expedites_pods_once_and_only_after_the_namespace_is_terminating()
    {
        var api = new NamespaceApi(Owned(), readsUntilGone: 2) { ReadsUntilTerminating = 2 };
        using var client = Client(api);

        await OwnedTestNamespace.WaitForRequestedDeletionAsync(
            client,
            Name,
            Uid,
            Identity,
            "on target 'default'",
            TimeSpan.FromSeconds(30));

        Assert.Equal(
            [
                $"GET /api/v1/namespaces/{Name}",
                $"GET /api/v1/namespaces/{Name}",
                $"DELETE /api/v1/namespaces/{Name}/pods",
                $"GET /api/v1/namespaces/{Name}",
                $"GET /api/v1/namespaces/{Name}",
            ],
            api.Requests.Select(request => request.Line));
    }

    [Fact]
    public async Task Requested_deletion_refuses_a_namespace_whose_ownership_changed()
    {
        var existing = Owned();
        existing.Metadata.Labels[TestRunIdentity.RunLabel] = "other-run";
        existing.Metadata.DeletionTimestamp = DateTime.UtcNow;
        var api = new NamespaceApi(existing, readsUntilGone: int.MaxValue);
        using var client = Client(api);

        await Assert.ThrowsAsync<InvalidOperationException>(() => OwnedTestNamespace.WaitForRequestedDeletionAsync(
            client,
            Name,
            Uid,
            Identity,
            "on target 'default'",
            TimeSpan.FromSeconds(30)));

        Assert.DoesNotContain(api.Requests, request => request.Method == HttpMethod.Delete);
    }

    private static V1Namespace Owned() => new()
    {
        ApiVersion = "v1",
        Kind = "Namespace",
        Metadata = new V1ObjectMeta
        {
            Name = Name,
            Uid = Uid,
            Labels = new Dictionary<string, string>(Identity.NamespaceLabels, StringComparer.Ordinal),
        },
    };

    private static k8s.Kubernetes Client(NamespaceApi api) =>
        new(new KubernetesClientConfiguration { Host = "http://kubernetes.test" }, api);

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Path,
        string Query,
        JsonNode? Body
    )
    {
        public string Line => $"{Method} {Path}";
    }

    private sealed class NamespaceApi(
        V1Namespace? existing,
        int readsUntilGone
    ) : DelegatingHandler
    {
        private int _reads;
        private int _readsAfterDelete;
        private bool _deleted;

        public List<RecordedRequest> Requests { get; } = [];

        /// <summary>Simulates a deletion requested by the product on this read; zero disables it.</summary>
        public int ReadsUntilTerminating { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!.AbsolutePath, request.RequestUri.Query, body));

            if (request.Method == HttpMethod.Get)
            {
                if (existing is not null && !_deleted && ReadsUntilTerminating > 0 && ++_reads >= ReadsUntilTerminating)
                {
                    existing.Metadata.DeletionTimestamp = DateTime.UtcNow;
                    _deleted = true;
                    return Json(request, HttpStatusCode.OK, KubernetesJson.Serialize(existing));
                }

                if (existing is null || (_deleted && ++_readsAfterDelete >= readsUntilGone))
                    return Json(request, HttpStatusCode.NotFound, """{"kind":"Status","apiVersion":"v1","code":404,"reason":"NotFound"}""");
                return Json(request, HttpStatusCode.OK, KubernetesJson.Serialize(existing));
            }

            if (request.Method == HttpMethod.Delete && request.RequestUri.AbsolutePath.EndsWith("/pods", StringComparison.Ordinal))
                return Json(request, HttpStatusCode.OK, """{"kind":"PodList","apiVersion":"v1","items":[]}""");

            if (request.Method == HttpMethod.Delete)
            {
                _deleted = true;
                return Json(request, HttpStatusCode.OK, KubernetesJson.Serialize(existing!));
            }

            return Json(request, HttpStatusCode.MethodNotAllowed, """{"kind":"Status","apiVersion":"v1","code":405}""");
        }

        private static HttpResponseMessage Json(HttpRequestMessage request, HttpStatusCode status, string body) =>
            new(status)
            {
                RequestMessage = request,
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
    }
}
