// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Xunit;

namespace Pole.Testing.Kubernetes;

/// <summary>
/// API server behavior that <see cref="FakeKubernetesApi"/> promises, checked against both the fake
/// and a real cluster.
/// </summary>
/// <remarks>
/// Derived classes supply a client and an empty namespace for each test. The fake runs these scenarios
/// in every pull request and the lab runs them nightly, so a divergence fails a run instead of hiding.
/// Scenarios use only the client and resources whose controllers do not change what they check:
/// Secrets, ConfigMaps, Services, ServiceAccounts, a custom resource of this contract, which no
/// operator reconciles, and a Deployment whose pods cannot be scheduled.
/// </remarks>
public abstract class KubernetesApiContract
{
    protected const string SampleGroup = "testing.vpole.cloud";
    protected const string SampleVersion = "v1";
    protected const string SamplePlural = "contractsamples";
    protected const string SampleKind = "ContractSample";

    protected abstract IKubernetes Client { get; }
    protected abstract string Namespace { get; }

    [Fact]
    public async Task Create_assigns_identity_and_rejects_a_duplicate_or_misplaced_object()
    {
        var created = await Client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Namespace);
        var duplicate = await Rejected(() => Client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Namespace));
        var misplaced = await Rejected(() =>
            Client.CoreV1.CreateNamespacedSecretAsync(Secret("other", ns: Namespace + "-other"), Namespace));
        var missing = await Rejected(() => Client.CoreV1.ReadNamespacedSecretAsync("missing", Namespace));
        var noNamespace = await Rejected(() =>
            Client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Namespace + "-missing"));
        var generated = Secret("unused");
        generated.Metadata.Name = null;
        generated.Metadata.GenerateName = "generated-";
        var named = await Client.CoreV1.CreateNamespacedSecretAsync(generated, Namespace);

        Assert.False(string.IsNullOrEmpty(created.Metadata.Uid));
        Assert.False(string.IsNullOrEmpty(created.Metadata.ResourceVersion));
        Assert.NotNull(created.Metadata.CreationTimestamp);
        Assert.Equal(Namespace, created.Metadata.NamespaceProperty);
        AssertStatus(duplicate, HttpStatusCode.Conflict, "AlreadyExists");
        AssertStatus(misplaced, HttpStatusCode.BadRequest, "BadRequest");
        AssertStatus(missing, HttpStatusCode.NotFound, "NotFound");
        AssertStatus(noNamespace, HttpStatusCode.NotFound, "NotFound");
        Assert.StartsWith("generated-", named.Metadata.Name, StringComparison.Ordinal);
        Assert.True(named.Metadata.Name.Length > "generated-".Length);
    }

    [Fact]
    public async Task Replace_enforces_resource_version_and_uid_and_an_unchanged_write_keeps_the_version()
    {
        var created = await Client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Namespace);
        var changed = Secret("db");
        changed.Metadata.ResourceVersion = created.Metadata.ResourceVersion;
        changed.Metadata.Labels = new Dictionary<string, string> { ["tier"] = "data" };

        var replaced = await Client.CoreV1.ReplaceNamespacedSecretAsync(changed, "db", Namespace);
        var unchanged = await Client.CoreV1.ReplaceNamespacedSecretAsync(replaced, "db", Namespace);
        var stale = await Rejected(() => Client.CoreV1.ReplaceNamespacedSecretAsync(changed, "db", Namespace));
        var foreign = Clone(replaced);
        foreign.Metadata.Uid = Guid.NewGuid().ToString();
        var otherUid = await Rejected(() => Client.CoreV1.ReplaceNamespacedSecretAsync(foreign, "db", Namespace));

        Assert.NotEqual(created.Metadata.ResourceVersion, replaced.Metadata.ResourceVersion);
        Assert.Equal(replaced.Metadata.ResourceVersion, unchanged.Metadata.ResourceVersion);
        Assert.Equal(created.Metadata.Uid, replaced.Metadata.Uid);
        Assert.Equal(created.Metadata.CreationTimestamp, replaced.Metadata.CreationTimestamp);
        AssertStatus(stale, HttpStatusCode.Conflict, "Conflict");
        AssertStatus(otherUid, HttpStatusCode.Conflict, "Conflict");
    }

    [Fact]
    public async Task Built_in_resources_accept_an_unconditional_replace_but_custom_resources_do_not()
    {
        await Client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Namespace);
        await CreateSampleAsync("web");
        var unconditional = Secret("db");
        unconditional.Metadata.Labels = new Dictionary<string, string> { ["tier"] = "data" };

        var replaced = await Client.CoreV1.ReplaceNamespacedSecretAsync(unconditional, "db", Namespace);
        var custom = await Rejected(() => Client.CustomObjects.ReplaceNamespacedCustomObjectAsync(
            Sample("web", port: "metrics"),
            SampleGroup,
            SampleVersion,
            Namespace,
            SamplePlural,
            "web"));

        Assert.Equal("data", replaced.Metadata.Labels["tier"]);
        AssertStatus(custom, HttpStatusCode.UnprocessableEntity, "Invalid");
    }

    [Fact]
    public async Task Custom_resource_status_is_kept_by_main_writes_and_only_spec_changes_increment_generation()
    {
        var created = await CreateSampleAsync("web");
        var withStatus = Body(created);
        withStatus["status"] = new Dictionary<string, object> { ["bindings"] = Array.Empty<object>() };
        var statusWritten = await Element(
            Client.CustomObjects.ReplaceNamespacedCustomObjectStatusAsync(
                withStatus,
                SampleGroup,
                SampleVersion,
                Namespace,
                SamplePlural,
                "web"));

        var relabel = Body(statusWritten);
        relabel.Remove("status");
        Metadata(relabel)["labels"] = new Dictionary<string, string> { ["release"] = "2" };
        var relabeled = await ReplaceSampleAsync(relabel);
        var respec = Body(relabeled);
        respec["spec"] = Sample("web", port: "metrics")["spec"];
        var respecified = await ReplaceSampleAsync(respec);

        Assert.Equal(1, Generation(created));
        Assert.True(statusWritten.TryGetProperty("status", out _));
        Assert.Equal(1, Generation(relabeled));
        Assert.True(relabeled.TryGetProperty("status", out _));
        Assert.Equal(2, Generation(respecified));
        Assert.True(respecified.TryGetProperty("status", out _));
    }

    [Fact]
    public async Task Delete_checks_preconditions_and_a_finalizer_holds_the_object_until_it_is_removed()
    {
        var plain = await Client.CoreV1.CreateNamespacedSecretAsync(Secret("plain"), Namespace);
        var held = Secret("held");
        held.Metadata.Finalizers = ["vpole.cloud/contract-test"];
        await Client.CoreV1.CreateNamespacedSecretAsync(held, Namespace);

        try
        {
            var wrongUid = await Rejected(() => Client.CoreV1.DeleteNamespacedSecretAsync(
                "plain",
                Namespace,
                new V1DeleteOptions { Preconditions = new V1Preconditions { Uid = Guid.NewGuid().ToString() } }));
            var wrongVersion = await Rejected(() => Client.CoreV1.DeleteNamespacedSecretAsync(
                "plain",
                Namespace,
                new V1DeleteOptions { Preconditions = new V1Preconditions { ResourceVersion = "1" } }));
            var removed = await Client.CoreV1.DeleteNamespacedSecretAsync(
                "plain",
                Namespace,
                new V1DeleteOptions
                {
                    Preconditions = new V1Preconditions
                        { Uid = plain.Metadata.Uid, ResourceVersion = plain.Metadata.ResourceVersion },
                });
            var pending = await Client.CoreV1.DeleteNamespacedSecretAsync("held", Namespace);
            var terminating = await Client.CoreV1.ReadNamespacedSecretAsync("held", Namespace);

            AssertStatus(wrongUid, HttpStatusCode.Conflict, "Conflict");
            AssertStatus(wrongVersion, HttpStatusCode.Conflict, "Conflict");
            AssertStatus(
                await Rejected(() => Client.CoreV1.ReadNamespacedSecretAsync("plain", Namespace)),
                HttpStatusCode.NotFound,
                "NotFound");
            Assert.NotNull(terminating.Metadata.DeletionTimestamp);
            // An immediate deletion reports a Status; a deletion held by a finalizer returns the object.
            Assert.Equal(("Status", "Success"), (removed.Kind, removed.Status));
            Assert.Equal("Secret", pending.Kind);
        }
        finally
        {
            // A finalizer left behind would keep the test namespace from ever being deleted.
            await ReleaseAsync("held");
        }

        AssertStatus(
            await Rejected(() => Client.CoreV1.ReadNamespacedSecretAsync("held", Namespace)),
            HttpStatusCode.NotFound,
            "NotFound");
    }

    private async Task ReleaseAsync(string name)
    {
        var current = await Client.CoreV1.ReadNamespacedSecretAsync(name, Namespace);
        current.Metadata.Finalizers = [];
        await Client.CoreV1.ReplaceNamespacedSecretAsync(current, name, Namespace);
    }

    [Fact]
    public async Task Immediate_delete_returns_a_status_or_the_object_depending_on_the_resource()
    {
        await Client.CoreV1.CreateNamespacedConfigMapAsync(
            new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "settings" } },
            Namespace);
        await Client.CoreV1.CreateNamespacedServiceAsync(Service("web"), Namespace);
        await Client.CoreV1.CreateNamespacedServiceAccountAsync(
            new V1ServiceAccount { Metadata = new V1ObjectMeta { Name = "worker" } },
            Namespace);

        var configMap = await Client.CoreV1.DeleteNamespacedConfigMapAsync("settings", Namespace);
        var service = await Client.CoreV1.DeleteNamespacedServiceAsync("web", Namespace);
        var account = await Client.CoreV1.DeleteNamespacedServiceAccountAsync("worker", Namespace);

        Assert.Equal(("Status", "Success"), (configMap.Kind, configMap.Status));
        Assert.Equal("web", service.Metadata.Name);
        Assert.Equal("worker", account.Metadata.Name);
    }

    [Fact]
    public async Task A_service_gets_a_cluster_ip_that_a_replace_without_one_keeps()
    {
        var created = await Client.CoreV1.CreateNamespacedServiceAsync(Service("web"), Namespace);
        var resubmitted = Service("web");
        resubmitted.Metadata.Labels = new Dictionary<string, string> { ["tier"] = "web" };

        var replaced = await Client.CoreV1.ReplaceNamespacedServiceAsync(resubmitted, "web", Namespace);

        Assert.Equal("ClusterIP", created.Spec.Type);
        Assert.False(string.IsNullOrEmpty(created.Spec.ClusterIP));
        Assert.Equal([created.Spec.ClusterIP], created.Spec.ClusterIPs);
        Assert.Equal(created.Spec.ClusterIP, replaced.Spec.ClusterIP);
        Assert.Equal(created.Spec.ClusterIPs, replaced.Spec.ClusterIPs);
        Assert.Equal("web", replaced.Metadata.Labels["tier"]);
    }

    [Fact]
    public async Task The_server_reports_its_version_and_answers_access_reviews_without_storing_them()
    {
        var version = await Client.Version.GetCodeAsync();
        var review = await Client.AuthorizationV1.CreateSelfSubjectAccessReviewAsync(
            new V1SelfSubjectAccessReview
            {
                Spec = new V1SelfSubjectAccessReviewSpec
                {
                    ResourceAttributes = new V1ResourceAttributes { Resource = "namespaces", Verb = "get" },
                },
            });

        Assert.StartsWith("v1.", version.GitVersion, StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(version.Major));
        Assert.True(review.Status.Allowed);
        Assert.Equal("namespaces", review.Spec.ResourceAttributes.Resource);
        Assert.Null(review.Metadata?.Uid);
    }

    [Fact]
    public async Task List_applies_label_and_field_selectors_and_pages_with_continue()
    {
        foreach (var (name, tier) in new[] { ("a", "web"), ("b", "db"), ("c", null), ("d", "web") })
        {
            var secret = Secret(name);
            if (tier is not null)
                secret.Metadata.Labels = new Dictionary<string, string> { ["tier"] = tier };
            await Client.CoreV1.CreateNamespacedSecretAsync(secret, Namespace);
        }

        async Task<string[]> Names(string? labels = null, string? fields = null) =>
            (await Client.CoreV1.ListNamespacedSecretAsync(Namespace, labelSelector: labels, fieldSelector: fields))
            .Items
            .Select(item => item.Metadata.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["a", "d"], await Names("tier=web"));
        Assert.Equal(["b", "c"], await Names("tier!=web"));
        Assert.Equal(["a", "b", "d"], await Names("tier"));
        Assert.Equal(["c"], await Names("!tier"));
        Assert.Equal(["b"], await Names("tier in (db,cache),tier notin (web)"));
        Assert.Equal(["c"], await Names(fields: "metadata.name=c"));
        Assert.Equal(["a", "b", "c", "d"], await Names(fields: "type=Opaque"));
        AssertStatus(
            await Rejected(() => Names(fields: "metadata.labels.tier=web")),
            HttpStatusCode.BadRequest,
            "BadRequest");
        var pages = new List<string>();
        string? next = null;
        var count = 0;
        do
        {
            var page = await Client.CoreV1.ListNamespacedSecretAsync(Namespace, limit: 3, continueParameter: next);
            Assert.InRange(page.Items.Count, 1, 3);
            pages.AddRange(page.Items.Select(item => item.Metadata.Name));
            next = page.Metadata.ContinueProperty;
            count++;
        } while (!string.IsNullOrEmpty(next));

        Assert.Equal(2, count);
        Assert.Equal(["a", "b", "c", "d"], pages.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Patches_merge_remove_and_test_fields()
    {
        await CreateSampleAsync("web");

        var merged = await PatchSampleAsync(
            """{"metadata":{"labels":{"release":"2","stale":null}},"spec":{"jobLabel":"app"}}""",
            V1Patch.PatchType.MergePatch);
        var removed = await PatchSampleAsync("""{"spec":{"jobLabel":null}}""", V1Patch.PatchType.MergePatch);
        var failedTest = await Rejected(() => PatchSampleAsync(
            """[{"op":"test","path":"/metadata/uid","value":"other"},{"op":"add","path":"/spec/jobLabel","value":"x"}]""",
            V1Patch.PatchType.JsonPatch));
        var uid = removed.GetProperty("metadata").GetProperty("uid").GetString();
        var guarded = await PatchSampleAsync(
            $$"""[{"op":"test","path":"/metadata/uid","value":"{{uid}}"},{"op":"add","path":"/spec/jobLabel","value":"team"}]""",
            V1Patch.PatchType.JsonPatch);
        var stale = await Rejected(() => PatchSampleAsync(
            """{"metadata":{"resourceVersion":"1"},"spec":{"jobLabel":"stale"}}""",
            V1Patch.PatchType.MergePatch));

        Assert.Equal("2", merged.GetProperty("metadata").GetProperty("labels").GetProperty("release").GetString());
        Assert.Equal("app", merged.GetProperty("spec").GetProperty("jobLabel").GetString());
        Assert.False(removed.GetProperty("spec").TryGetProperty("jobLabel", out _));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failedTest.Response.StatusCode);
        Assert.Equal("team", guarded.GetProperty("spec").GetProperty("jobLabel").GetString());
        AssertStatus(stale, HttpStatusCode.Conflict, "Conflict");
    }

    [Fact]
    public async Task Watch_replays_from_a_resource_version_and_translates_selector_changes()
    {
        var start = await Client.CoreV1.ListNamespacedSecretAsync(Namespace);
        var a = Secret("a");
        a.Metadata.Labels = new Dictionary<string, string> { ["app"] = "web" };
        var b = Secret("b");
        b.Metadata.Labels = new Dictionary<string, string> { ["app"] = "db" };
        await Client.CoreV1.CreateNamespacedSecretAsync(a, Namespace);
        var storedB = await Client.CoreV1.CreateNamespacedSecretAsync(b, Namespace);
        storedB.Metadata.Labels["app"] = "web";
        await Client.CoreV1.ReplaceNamespacedSecretAsync(storedB, "b", Namespace);
        var storedA = await Client.CoreV1.ReadNamespacedSecretAsync("a", Namespace);
        storedA.Metadata.Labels["app"] = "db";
        await Client.CoreV1.ReplaceNamespacedSecretAsync(storedA, "a", Namespace);
        await Client.CoreV1.DeleteNamespacedSecretAsync("b", Namespace);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var events = new List<string>();
        await foreach (var (type, secret) in Client.CoreV1.WatchListNamespacedSecretAsync(
                           Namespace,
                           labelSelector: "app=web",
                           resourceVersion: start.Metadata.ResourceVersion,
                           cancellationToken: cancellation.Token))
        {
            events.Add($"{type} {secret.Metadata.Name}");
            if (events.Count == 4)
                break;
        }

        Assert.Equal(["Added a", "Added b", "Deleted a", "Deleted b"], events);
    }

    [Fact]
    public async Task Watch_from_an_expired_resource_version_reports_gone()
    {
        await Client.CoreV1.CreateNamespacedSecretAsync(Secret("db"), Namespace);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var error = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();

        await foreach (var (type, secret) in Client.CoreV1.WatchListNamespacedSecretAsync(
                           Namespace,
                           resourceVersion: "1",
                           onError: exception => error.TrySetResult(exception),
                           cancellationToken: cancellation.Token))
            events.Add($"{type} {secret.Metadata.Name}");

        var expired = Assert.IsType<KubernetesException>(await error.Task.WaitAsync(cancellation.Token));
        Assert.Empty(events);
        Assert.Equal(410, expired.Status.Code);
        Assert.Equal("Expired", expired.Status.Reason);
    }

    [Fact]
    public async Task Scale_reads_and_replaces_the_replica_count_with_resource_version_preconditions()
    {
        var created = await Client.AppsV1.CreateNamespacedDeploymentAsync(UnschedulableDeployment("web"), Namespace);

        var read = await Client.AppsV1.ReadNamespacedDeploymentScaleAsync("web", Namespace);
        var scaled = await Client.AppsV1.ReplaceNamespacedDeploymentScaleAsync(
            new V1Scale { Metadata = new V1ObjectMeta { Name = "web" }, Spec = new V1ScaleSpec { Replicas = 2 } },
            "web",
            Namespace);
        // The unconditional write above changed the spec, so the version the scale was read at is stale.
        read.Spec.Replicas = 3;
        var stale = await Rejected(() => Client.AppsV1.ReplaceNamespacedDeploymentScaleAsync(read, "web", Namespace));
        var deployment = await Client.AppsV1.ReadNamespacedDeploymentAsync("web", Namespace);

        Assert.Equal("web", scaled.Metadata.Name);
        Assert.Equal(created.Metadata.Uid, scaled.Metadata.Uid);
        Assert.Equal(2, scaled.Spec.Replicas);
        AssertStatus(stale, HttpStatusCode.Conflict, "Conflict");
        Assert.Equal(2, deployment.Spec.Replicas);
        Assert.Equal(created.Metadata.Generation + 1, deployment.Metadata.Generation);
    }

    [Fact]
    public async Task Delete_collection_removes_selected_objects_and_a_finalizer_holds_its_object()
    {
        foreach (var (name, tier, finalized) in new[] { ("a", "web", false), ("b", "db", false), ("c", "web", true) })
        {
            var secret = Secret(name);
            secret.Metadata.Labels = new Dictionary<string, string> { ["tier"] = tier };
            if (finalized)
                secret.Metadata.Finalizers = ["vpole.cloud/contract-test"];
            await Client.CoreV1.CreateNamespacedSecretAsync(secret, Namespace);
        }

        await Client.CoreV1.DeleteCollectionNamespacedSecretAsync(Namespace, labelSelector: "tier=web");
        var remaining = await Client.CoreV1.ListNamespacedSecretAsync(Namespace);
        var held = await Client.CoreV1.ReadNamespacedSecretAsync("c", Namespace);
        held.Metadata.Finalizers = [];
        await Client.CoreV1.ReplaceNamespacedSecretAsync(held, "c", Namespace);
        var released = await Client.CoreV1.ListNamespacedSecretAsync(Namespace);

        Assert.Equal(["b", "c"], remaining.Items.Select(item => item.Metadata.Name).Order(StringComparer.Ordinal));
        Assert.NotNull(held.Metadata.DeletionTimestamp);
        Assert.Equal(["b"], released.Items.Select(item => item.Metadata.Name));
    }

    private Task<JsonElement> CreateSampleAsync(string name) => Element(
        Client.CustomObjects.CreateNamespacedCustomObjectAsync(
            Sample(name),
            SampleGroup,
            SampleVersion,
            Namespace,
            SamplePlural));

    private Task<JsonElement> ReplaceSampleAsync(Dictionary<string, object?> body) => Element(
        Client.CustomObjects.ReplaceNamespacedCustomObjectAsync(
            body,
            SampleGroup,
            SampleVersion,
            Namespace,
            SamplePlural,
            (string)Metadata(body)["name"]!));

    private Task<JsonElement> PatchSampleAsync(string patch, V1Patch.PatchType type) => Element(
        Client.CustomObjects.PatchNamespacedCustomObjectAsync(
            new V1Patch(patch, type),
            SampleGroup,
            SampleVersion,
            Namespace,
            SamplePlural,
            "web"));

    private static async Task<JsonElement> Element(Task<object> response) =>
        JsonSerializer.SerializeToElement(await response);

    private static Dictionary<string, object?> Body(JsonElement item) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(item.GetRawText())!;

    private static Dictionary<string, object?> Metadata(Dictionary<string, object?> body)
    {
        var metadata = body["metadata"] is JsonElement element
            ? JsonSerializer.Deserialize<Dictionary<string, object?>>(element.GetRawText())!
            : (Dictionary<string, object?>)body["metadata"]!;
        body["metadata"] = metadata;
        if (metadata["name"] is JsonElement name)
            metadata["name"] = name.GetString();
        return metadata;
    }

    private static long Generation(JsonElement item) =>
        item.GetProperty("metadata").GetProperty("generation").GetInt64();

    private static Dictionary<string, object?> Sample(string name, string port = "http") => new()
    {
        ["apiVersion"] = $"{SampleGroup}/{SampleVersion}",
        ["kind"] = SampleKind,
        ["metadata"] = new Dictionary<string, object?> { ["name"] = name },
        ["spec"] = new Dictionary<string, object?>
        {
            ["endpoints"] = new[] { new Dictionary<string, object?> { ["port"] = port } },
            ["selector"] = new Dictionary<string, object?>
                { ["matchLabels"] = new Dictionary<string, string> { ["app"] = name } },
        },
    };

    private static V1Service Service(string name) => new()
    {
        Metadata = new V1ObjectMeta { Name = name },
        Spec = new V1ServiceSpec { Ports = [new V1ServicePort { Port = 80 }] },
    };

    /// <summary>
    /// A Deployment whose pods can never be scheduled, so the lab controller changes only its status and
    /// annotations, never the replica count the scale scenario checks.
    /// </summary>
    private static V1Deployment UnschedulableDeployment(string name) => new()
    {
        Metadata = new V1ObjectMeta { Name = name },
        Spec = new V1DeploymentSpec
        {
            Replicas = 0,
            Selector = new V1LabelSelector { MatchLabels = new Dictionary<string, string> { ["app"] = name } },
            Template = new V1PodTemplateSpec
            {
                Metadata = new V1ObjectMeta { Labels = new Dictionary<string, string> { ["app"] = name } },
                Spec = new V1PodSpec
                {
                    NodeSelector = new Dictionary<string, string> { ["vpole.cloud/contract-test"] = "unschedulable" },
                    Containers = [new V1Container { Name = "app", Image = "registry.invalid/pole/contract:0" }],
                },
            },
        },
    };

    private static V1Secret Secret(string name, string? ns = null) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns },
        Data = new Dictionary<string, byte[]> { ["value"] = "contract"u8.ToArray() },
    };

    private static V1Secret Clone(V1Secret secret) =>
        KubernetesJson.Deserialize<V1Secret>(KubernetesJson.Serialize(secret));

    private static async Task<HttpOperationException> Rejected(Func<Task> action) =>
        await Assert.ThrowsAsync<HttpOperationException>(action);

    private static void AssertStatus(
        HttpOperationException exception,
        HttpStatusCode status,
        string reason)
    {
        Assert.Equal(status, exception.Response.StatusCode);
        using var body = JsonDocument.Parse(exception.Response.Content);
        Assert.Equal("Status", body.RootElement.GetProperty("kind").GetString());
        Assert.Equal(reason, body.RootElement.GetProperty("reason").GetString());
    }
}
