// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Testing.Tests;

public sealed class FakeKubernetesApiTests
{
    private const string Ns = "apps";

    [Fact]
    public async Task Create_assigns_server_metadata_and_rejects_a_duplicate_name()
    {
        var api = new FakeKubernetesApi().AddNamespace(Ns).AddNamespace("other");
        using var client = api.CreateClient();

        var created = await client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Ns);

        Assert.False(string.IsNullOrEmpty(created.Metadata.Uid));
        Assert.Equal(Ns, created.Metadata.NamespaceProperty);
        Assert.NotNull(created.Metadata.CreationTimestamp);
        Assert.Equal(api.ResourceVersion.ToString(), created.Metadata.ResourceVersion);
        var duplicate = await Assert.ThrowsAsync<HttpOperationException>(() =>
            client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Ns));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.Response.StatusCode);
        Assert.Contains("AlreadyExists", duplicate.Response.Content, StringComparison.Ordinal);
        var other = await Assert.ThrowsAsync<HttpOperationException>(() =>
            client.CoreV1.CreateNamespacedSecretAsync(Secret("db", ns: "other"), Ns));
        Assert.Equal(HttpStatusCode.BadRequest, other.Response.StatusCode);
    }

    [Fact]
    public async Task Replace_requires_the_current_resource_version_and_keeps_server_owned_metadata()
    {
        var api = new FakeKubernetesApi().AddNamespace(Ns).AddNamespace("other");
        using var client = api.CreateClient();
        var created = await client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Ns);

        var changed = Secret("db");
        changed.Metadata.ResourceVersion = created.Metadata.ResourceVersion;
        changed.Metadata.Labels = new Dictionary<string, string> { ["tier"] = "data" };
        var replaced = await client.CoreV1.ReplaceNamespacedSecretAsync(changed, "db", Ns);
        var unchanged = await client.CoreV1.ReplaceNamespacedSecretAsync(replaced, "db", Ns);
        changed.Metadata.Labels["tier"] = "stale";
        var stale = await Assert.ThrowsAsync<HttpOperationException>(() =>
            client.CoreV1.ReplaceNamespacedSecretAsync(changed, "db", Ns));
        replaced.Metadata.Uid = "another-object";
        var otherUid = await Assert.ThrowsAsync<HttpOperationException>(() =>
            client.CoreV1.ReplaceNamespacedSecretAsync(replaced, "db", Ns));

        Assert.Equal(created.Metadata.Uid, unchanged.Metadata.Uid);
        Assert.Equal(created.Metadata.CreationTimestamp, unchanged.Metadata.CreationTimestamp);
        Assert.NotEqual(created.Metadata.ResourceVersion, replaced.Metadata.ResourceVersion);
        Assert.Equal(replaced.Metadata.ResourceVersion, unchanged.Metadata.ResourceVersion);
        Assert.Equal(HttpStatusCode.Conflict, stale.Response.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, otherUid.Response.StatusCode);
        Assert.Equal("data", api.Get<V1Secret>(Ns, "db")!.Metadata.Labels["tier"]);
    }

    [Fact]
    public async Task Main_resource_writes_keep_status_and_only_spec_changes_increment_generation()
    {
        var api = new FakeKubernetesApi().AddNamespace(Ns).AddNamespace("other");
        using var client = api.CreateClient();
        var created = await client.AppsV1.CreateNamespacedDeploymentAsync(Deployment("web", replicas: 1), Ns);
        api.Modify<V1Deployment>(
            Ns,
            "web",
            deployment => deployment.Status = new V1DeploymentStatus { ReadyReplicas = 1 });

        var current = await client.AppsV1.ReadNamespacedDeploymentAsync("web", Ns);
        current.Metadata.Labels = new Dictionary<string, string> { ["release"] = "2" };
        current.Status.ReadyReplicas = 7;
        var relabeled = await client.AppsV1.ReplaceNamespacedDeploymentAsync(current, "web", Ns);
        relabeled.Spec.Replicas = 3;
        var scaled = await client.AppsV1.ReplaceNamespacedDeploymentAsync(relabeled, "web", Ns);
        scaled.Status.ObservedGeneration = scaled.Metadata.Generation;
        scaled.Spec.Replicas = 9;
        var observed = await client.AppsV1.ReplaceNamespacedDeploymentStatusAsync(scaled, "web", Ns);

        Assert.Equal(1, created.Metadata.Generation);
        Assert.Equal(1, relabeled.Metadata.Generation);
        Assert.Equal(1, relabeled.Status.ReadyReplicas);
        Assert.Equal(2, scaled.Metadata.Generation);
        Assert.Equal(2, observed.Status.ObservedGeneration);
        Assert.Equal(3, observed.Spec.Replicas);
    }

    [Fact]
    public async Task Delete_checks_preconditions_and_finalizers_hold_the_object_until_they_are_removed()
    {
        var api = new FakeKubernetesApi().AddNamespace(Ns).AddNamespace("other");
        using var client = api.CreateClient();
        var plain = await client.CoreV1.CreateNamespacedSecretAsync(Secret("plain"), Ns);
        var held = Secret("held");
        held.Metadata.Finalizers = ["example.com/cleanup"];
        await client.CoreV1.CreateNamespacedSecretAsync(held, Ns);

        var wrongUid = await Assert.ThrowsAsync<HttpOperationException>(() => client.CoreV1.DeleteNamespacedSecretAsync(
            "plain",
            Ns,
            new V1DeleteOptions { Preconditions = new V1Preconditions { Uid = "other" } }));
        var wrongVersion = await Assert.ThrowsAsync<HttpOperationException>(() =>
            client.CoreV1.DeleteNamespacedSecretAsync(
                "plain",
                Ns,
                new V1DeleteOptions { Preconditions = new V1Preconditions { ResourceVersion = "1" } }));
        await client.CoreV1.DeleteNamespacedSecretAsync(
            "plain",
            Ns,
            new V1DeleteOptions
            {
                Preconditions = new V1Preconditions
                    { Uid = plain.Metadata.Uid, ResourceVersion = plain.Metadata.ResourceVersion },
            });
        await client.CoreV1.DeleteNamespacedSecretAsync("held", Ns);
        var terminating = api.Get<V1Secret>(Ns, "held")!;
        var released = api.Modify<V1Secret>(Ns, "held", secret => secret.Metadata.Finalizers = []);

        Assert.Equal(HttpStatusCode.Conflict, wrongUid.Response.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, wrongVersion.Response.StatusCode);
        Assert.Null(api.Get<V1Secret>(Ns, "plain"));
        Assert.NotNull(terminating.Metadata.DeletionTimestamp);
        Assert.Null(released);
        var missing = await Assert.ThrowsAsync<HttpOperationException>(() =>
            client.CoreV1.ReadNamespacedSecretAsync("held", Ns));
        Assert.Equal(HttpStatusCode.NotFound, missing.Response.StatusCode);
    }

    [Fact]
    public async Task List_applies_label_and_field_selectors_across_namespaces_and_pages_with_continue()
    {
        var api = new FakeKubernetesApi().AddNamespace(Ns).AddNamespace("other");
        using var client = api.CreateClient();
        foreach (var (ns, name, tier) in new[]
                 {
                     (Ns, "a", "web"), (Ns, "b", "db"), (Ns, "c", null), ("other", "d", "web"), (Ns, "e", "web"),
                 })
        {
            var secret = Secret(name);
            if (tier is not null)
                secret.Metadata.Labels = new Dictionary<string, string> { ["tier"] = tier };
            await client.CoreV1.CreateNamespacedSecretAsync(secret, ns);
        }

        static string[] Names(V1SecretList list) => list.Items.Select(item => item.Metadata.Name).ToArray();

        Assert.Equal(["a", "e"], Names(await client.CoreV1.ListNamespacedSecretAsync(Ns, labelSelector: "tier=web")));
        Assert.Equal(["b", "c"], Names(await client.CoreV1.ListNamespacedSecretAsync(Ns, labelSelector: "tier!=web")));
        Assert.Equal(["a", "b", "e"], Names(await client.CoreV1.ListNamespacedSecretAsync(Ns, labelSelector: "tier")));
        Assert.Equal(["c"], Names(await client.CoreV1.ListNamespacedSecretAsync(Ns, labelSelector: "!tier")));
        Assert.Equal(
            ["b"],
            Names(
                await client.CoreV1.ListNamespacedSecretAsync(
                    Ns,
                    labelSelector: "tier in (db,cache),tier notin (web)")));
        Assert.Equal(["e"], Names(await client.CoreV1.ListNamespacedSecretAsync(Ns, fieldSelector: "metadata.name=e")));
        Assert.Equal(
            ["a", "e", "d"],
            Names(await client.CoreV1.ListSecretForAllNamespacesAsync(labelSelector: "tier=web")));
        var first = await client.CoreV1.ListNamespacedSecretAsync(Ns, limit: 3);
        var second = await client.CoreV1.ListNamespacedSecretAsync(
            Ns,
            limit: 3,
            continueParameter: first.Metadata.ContinueProperty);
        Assert.Equal(["a", "b", "c"], Names(first));
        Assert.Equal(["e"], Names(second));
        Assert.Null(second.Metadata.ContinueProperty);
    }

    [Fact]
    public async Task Custom_resources_require_registration_and_resource_version_and_support_both_patch_types()
    {
        var api = new FakeKubernetesApi().AddNamespace(Ns).AddNamespace("other");
        using var client = api.CreateClient();
        var unknown = await Assert.ThrowsAsync<HttpOperationException>(() =>
            client.CustomObjects.CreateNamespacedCustomObjectAsync(
                Cluster("pg"),
                "postgresql.cnpg.io",
                "v1",
                Ns,
                "clusters"));
        api.RegisterCustomResource("postgresql.cnpg.io", "v1", "clusters", "Cluster");

        await client.CustomObjects.CreateNamespacedCustomObjectAsync(
            Cluster("pg"),
            "postgresql.cnpg.io",
            "v1",
            Ns,
            "clusters");
        var withoutVersion = await Assert.ThrowsAsync<HttpOperationException>(() =>
            client.CustomObjects.ReplaceNamespacedCustomObjectAsync(
                Cluster("pg", instances: 2),
                "postgresql.cnpg.io",
                "v1",
                Ns,
                "clusters",
                "pg"));
        await client.CustomObjects.PatchNamespacedCustomObjectAsync(
            new V1Patch("""{"spec":{"instances":3}}""", V1Patch.PatchType.MergePatch),
            "postgresql.cnpg.io",
            "v1",
            Ns,
            "clusters",
            "pg");
        var failedTest = await Assert.ThrowsAsync<HttpOperationException>(() =>
            client.CustomObjects.PatchNamespacedCustomObjectAsync(
                new V1Patch(
                    """[{"op":"test","path":"/metadata/uid","value":"other"},{"op":"replace","path":"/spec/instances","value":5}]""",
                    V1Patch.PatchType.JsonPatch),
                "postgresql.cnpg.io",
                "v1",
                Ns,
                "clusters",
                "pg"));
        await client.CustomObjects.PatchNamespacedCustomObjectAsync(
            new V1Patch("""[{"op":"replace","path":"/spec/instances","value":4}]""", V1Patch.PatchType.JsonPatch),
            "postgresql.cnpg.io",
            "v1",
            Ns,
            "clusters",
            "pg");

        Assert.Equal(HttpStatusCode.NotFound, unknown.Response.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, withoutVersion.Response.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failedTest.Response.StatusCode);
        var stored = api.Get("postgresql.cnpg.io/v1", "clusters", Ns, "pg")!;
        Assert.Equal(4, stored["spec"]!["instances"]!.GetValue<int>());
        Assert.Equal(3, stored["metadata"]!["generation"]!.GetValue<long>());
    }

    [Fact]
    public async Task Watch_replays_from_a_resource_version_and_translates_selector_changes()
    {
        var api = new FakeKubernetesApi().AddNamespace(Ns).AddNamespace("other");
        using var client = api.CreateClient();
        var before = await client.CoreV1.CreateNamespacedPodAsync(Pod("before", "web"), Ns);
        await client.CoreV1.CreateNamespacedPodAsync(Pod("after", "web"), Ns);
        api.Modify<V1Pod>(Ns, "before", pod => pod.Metadata.Labels["app"] = "db");
        await client.CoreV1.CreateNamespacedPodAsync(Pod("ignored", "db"), Ns);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = new List<string>();
        await foreach (var (type, pod) in client.CoreV1.WatchListNamespacedPodAsync(
                           Ns,
                           labelSelector: "app=web",
                           resourceVersion: before.Metadata.ResourceVersion,
                           cancellationToken: cancellation.Token))
        {
            events.Add($"{type} {pod.Metadata.Name}");
            if (events.Count == 2)
                api.Modify<V1Pod>(Ns, "ignored", item => item.Metadata.Labels["app"] = "web");
            if (events.Count == 3)
                break;
        }

        Assert.Equal(["Added after", "Deleted before", "Added ignored"], events);
    }

    [Fact]
    public async Task Watch_without_a_version_lists_current_objects_then_sends_bookmarks_and_reports_expired_history()
    {
        var api = new FakeKubernetesApi().AddNamespace(Ns).AddNamespace("other");
        using var client = api.CreateClient();
        var first = await client.CoreV1.CreateNamespacedPodAsync(Pod("first", "web"), Ns);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = new List<WatchEventType>();
        await foreach (var (type, _) in client.CoreV1.WatchListNamespacedPodAsync(
                           Ns,
                           allowWatchBookmarks: true,
                           cancellationToken: cancellation.Token))
        {
            events.Add(type);
            if (events.Count == 1)
                api.SendBookmarks();
            else
                break;
        }

        await client.CoreV1.CreateNamespacedPodAsync(Pod("second", "web"), Ns);
        api.CompactWatchHistory();
        var errors = new List<Exception>();
        var replayed = 0;
        await foreach (var _ in client.CoreV1.WatchListNamespacedPodAsync(
                           Ns,
                           resourceVersion: first.Metadata.ResourceVersion,
                           onError: errors.Add,
                           cancellationToken: cancellation.Token))
            replayed++;

        Assert.Equal([WatchEventType.Added, WatchEventType.Bookmark], events);
        Assert.Equal(0, replayed);
        Assert.Equal(410, Assert.IsType<KubernetesException>(Assert.Single(errors)).Status.Code);
    }

    [Fact]
    public async Task Terminating_namespace_rejects_new_content_until_its_deletion_is_completed()
    {
        var api = new FakeKubernetesApi();
        using var client = api.CreateClient();
        await client.CoreV1.CreateNamespaceAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = Ns } });
        await client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Ns);

        await client.CoreV1.DeleteNamespaceAsync(Ns);
        var terminating = await client.CoreV1.ReadNamespaceAsync(Ns);
        var rejected = await Assert.ThrowsAsync<HttpOperationException>(() =>
            client.CoreV1.CreateNamespacedSecretAsync(Secret("late"), Ns));
        api.CompleteNamespaceDeletion(Ns);

        Assert.Equal("Terminating", terminating.Status.Phase);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.Response.StatusCode);
        Assert.Null(api.Get<V1Namespace>(null, Ns));
        Assert.Null(api.Get<V1Secret>(Ns, "db"));
    }

    [Fact]
    public async Task Gates_hold_and_failures_answer_only_matching_requests_and_every_request_is_journaled()
    {
        var api = new FakeKubernetesApi().AddNamespace(Ns).AddNamespace("other");
        using var client = api.CreateClient();
        api.Fail(request => request.Is("create", "secrets"), HttpStatusCode.ServiceUnavailable);
        var unavailable = await Assert.ThrowsAsync<HttpOperationException>(() =>
            client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Ns));
        var created = await client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Ns);
        var gate = api.Gate(request => request.Is("update", "secrets", "db"));

        created.Metadata.Labels = new Dictionary<string, string> { ["writer"] = "delayed" };
        var delayed = client.CoreV1.ReplaceNamespacedSecretAsync(created, "db", Ns);
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        api.Modify<V1Secret>(
            Ns,
            "db",
            secret => secret.Metadata.Labels = new Dictionary<string, string> { ["writer"] = "other" });
        gate.Release();
        var conflict = await Assert.ThrowsAsync<HttpOperationException>(() => delayed);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.Response.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflict.Response.StatusCode);
        Assert.Equal("other", api.Get<V1Secret>(Ns, "db")!.Metadata.Labels["writer"]);
        Assert.Equal(
            ["create secrets", "create secrets", "update secrets"],
            api.Requests.Select(request => $"{request.Verb} {request.Resource}"));
        Assert.Equal("delayed", api.Requests[^1].Json!["metadata"]!["labels"]!["writer"]!.GetValue<string>());
    }

    [Fact]
    public async Task Scale_subresource_changes_replicas_and_pod_log_returns_the_configured_text()
    {
        var api = new FakeKubernetesApi().AddNamespace(Ns).AddNamespace("other");
        using var client = api.CreateClient();
        await client.AppsV1.CreateNamespacedDeploymentAsync(Deployment("web", replicas: 2), Ns);
        await client.CoreV1.CreateNamespacedPodAsync(Pod("web-1", "web"), Ns);
        api.SetPodLog(Ns, "web-1", "ready\n");

        var scale = await client.AppsV1.ReadNamespacedDeploymentScaleAsync("web", Ns);
        scale.Spec.Replicas = 4;
        await client.AppsV1.ReplaceNamespacedDeploymentScaleAsync(scale, "web", Ns);
        await using var log = await client.CoreV1.ReadNamespacedPodLogAsync("web-1", Ns);
        using var reader = new StreamReader(log, Encoding.UTF8);

        Assert.Equal("app=web", scale.Status.Selector);
        Assert.Equal(4, api.Get<V1Deployment>(Ns, "web")!.Spec.Replicas);
        Assert.Equal(2, api.Get<V1Deployment>(Ns, "web")!.Metadata.Generation);
        Assert.Equal("ready\n", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task Client_provider_serves_each_target_and_reports_unknown_or_failed_targets()
    {
        using var provider = new FakeKubernetesClientProvider();
        var first = provider.Add("first", isDefault: true);
        var second = provider.Add("second", new FakeKubernetesApi().AddNamespace(Ns));
        await (await provider.GetAsync("second")).CoreV1.CreateNamespacedSecretAsync(Secret("db"), Ns);
        var unknown = await Assert.ThrowsAsync<DeploymentTargetUnavailableException>(() => provider.GetAsync("third"));
        provider.Fail(
            "first",
            new DeploymentTargetUnavailableException("first", DeploymentTargetUnavailableReason.Disabled));
        var disabled = await Assert.ThrowsAsync<DeploymentTargetUnavailableException>(() => provider.GetDefaultAsync());
        provider.Recover("first");

        Assert.Same(await provider.GetDefaultAsync(), await provider.GetAsync("first"));
        Assert.Null(first.Get<V1Secret>(Ns, "db"));
        Assert.NotNull(second.Get<V1Secret>(Ns, "db"));
        Assert.Equal(DeploymentTargetUnavailableReason.NotFound, unknown.Reason);
        Assert.Equal(DeploymentTargetUnavailableReason.Disabled, disabled.Reason);
        Assert.Equal(["second", "third", "first", "first", "first"], provider.RequestedTargets);
        Assert.Equal(2, provider.DefaultRequests);
    }

    private static V1Secret Secret(string name, string? ns = null) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns },
        Data = new Dictionary<string, byte[]> { ["value"] = "secret"u8.ToArray() },
    };

    private static V1Pod Pod(string name, string app) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, Labels = new Dictionary<string, string> { ["app"] = app } },
        Spec = new V1PodSpec { Containers = [new V1Container { Name = "app", Image = "example/app:1" }] },
    };

    private static V1Deployment Deployment(string name, int replicas) => new()
    {
        Metadata = new V1ObjectMeta { Name = name },
        Spec = new V1DeploymentSpec
        {
            Replicas = replicas,
            Selector = new V1LabelSelector { MatchLabels = new Dictionary<string, string> { ["app"] = name } },
            Template = new V1PodTemplateSpec
            {
                Metadata = new V1ObjectMeta { Labels = new Dictionary<string, string> { ["app"] = name } },
                Spec = new V1PodSpec { Containers = [new V1Container { Name = "app", Image = "example/app:1" }] },
            },
        },
    };

    [Fact]
    public async Task Disconnect_fails_in_transport_without_changing_state()
    {
        var api = new FakeKubernetesApi().AddNamespace(Ns);
        using var client = api.CreateClient();
        api.Disconnect(request => request.Verb == "create", times: 1);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Ns));
        await client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Ns);

        Assert.Equal(HttpRequestError.ConnectionError, failure.HttpRequestError);
        Assert.Null(api.Requests[0].ResponseStatus);
        Assert.Single(api.List<V1Secret>(Ns));
    }

    [Fact]
    public async Task Untyped_list_returns_copies_of_a_registered_type_in_one_or_every_namespace()
    {
        var api = new FakeKubernetesApi().AddNamespace(Ns)
            .AddNamespace("other")
            .RegisterCustomResource("postgresql.cnpg.io", "v1", "clusters", "Cluster");
        using var client = api.CreateClient();
        foreach (var (ns, name) in new[] { (Ns, "b"), ("other", "a"), (Ns, "a") })
            await client.CustomObjects.CreateNamespacedCustomObjectAsync(
                Cluster(name),
                "postgresql.cnpg.io",
                "v1",
                ns,
                "clusters");

        var local = api.List("postgresql.cnpg.io/v1", "clusters", Ns);
        local[0]["spec"]!["instances"] = 9;

        Assert.Equal(["a", "b"], local.Select(item => (string)item["metadata"]!["name"]!));
        Assert.Equal(3, api.List("postgresql.cnpg.io/v1", "clusters").Count);
        Assert.Equal(1, (int)api.Get("postgresql.cnpg.io/v1", "clusters", Ns, "a")!["spec"]!["instances"]!);
        Assert.Throws<InvalidOperationException>(() => api.List("example.test/v1", "widgets"));
    }

    private static JsonElement Cluster(string name, int instances = 1) => JsonSerializer.SerializeToElement(
        new
        {
            apiVersion = "postgresql.cnpg.io/v1",
            kind = "Cluster",
            metadata = new { name },
            spec = new { instances },
        });
}
