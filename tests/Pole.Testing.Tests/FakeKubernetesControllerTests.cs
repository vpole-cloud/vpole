// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Testing.Kubernetes;
using Pole.Workloads;
using Xunit;

namespace Pole.Testing.Tests;

/// <summary>
/// The simulated controllers that make <see cref="FakeKubernetesApi"/> stand in for a cluster, checked
/// with the production workload observation.
/// </summary>
public sealed class FakeKubernetesControllerTests : IDisposable
{
    private const string Namespace = "workloads";
    private const string Key = PoleMetadataKeys.DeploymentGeneration;

    private static readonly WorkloadIdentityLabels Identity = new(
        "tenant",
        "group",
        "scope",
        "cell",
        "target",
        "pole-web-service",
        "resource",
        "deployment");

    private readonly FakeKubernetesApi _api = new FakeKubernetesApi().AddNamespace(Namespace).SimulateControllers();
    private readonly k8s.Kubernetes _client;

    public FakeKubernetesControllerTests() => _client = _api.CreateClient();

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task A_deployment_becomes_ready_and_a_new_template_replaces_its_pods()
    {
        await _client.AppsV1.CreateNamespacedDeploymentAsync(Deployment(generation: 1, replicas: 2), Namespace);

        var first = await ObserveDeploymentAsync(1);
        var firstPods = _api.List<V1Pod>(Namespace).Select(pod => pod.Metadata.Name).ToArray();
        var replaced = await _client.AppsV1.ReadNamespacedDeploymentAsync("api", Namespace);
        replaced.Metadata.Annotations[Key] = "2";
        replaced.Spec.Template.Metadata.Annotations[Key] = "2";
        await _client.AppsV1.ReplaceNamespacedDeploymentAsync(replaced, "api", Namespace);
        var second = await ObserveDeploymentAsync(2);

        Assert.True(first.Ready);
        Assert.Equal(2, first.Pods.Count);
        Assert.All(first.Pods, pod => Assert.Equal("Running", pod.Phase));
        Assert.True(second.Ready);
        Assert.Equal(2, second.Pods.Count);
        Assert.Empty(second.Pods.Select(pod => pod.Name).Intersect(firstPods));
        Assert.Single(_api.List<V1ReplicaSet>(Namespace));
        var pod = _api.List<V1Pod>(Namespace)[0];
        Assert.Equal("2", pod.Metadata.Annotations[Key]);
        Assert.False(string.IsNullOrEmpty(pod.Status.PodIP));
    }

    [Fact]
    public async Task Scaling_and_deleting_a_pod_keep_the_desired_count_and_deleting_the_deployment_removes_everything()
    {
        await _client.AppsV1.CreateNamespacedDeploymentAsync(Deployment(generation: 1, replicas: 3), Namespace);
        var scale = await _client.AppsV1.ReadNamespacedDeploymentScaleAsync("api", Namespace);
        scale.Spec.Replicas = 1;

        await _client.AppsV1.ReplaceNamespacedDeploymentScaleAsync(scale, "api", Namespace);
        var remaining = Assert.Single(_api.List<V1Pod>(Namespace));
        await _client.CoreV1.DeleteNamespacedPodAsync(remaining.Metadata.Name, Namespace);
        var recreated = Assert.Single(_api.List<V1Pod>(Namespace));
        var scaled = await ObserveDeploymentAsync(1);
        await _client.AppsV1.DeleteNamespacedDeploymentAsync("api", Namespace);

        Assert.NotEqual(remaining.Metadata.Name, recreated.Metadata.Name);
        Assert.True(scaled.Ready);
        Assert.Equal(1, scaled.DesiredReplicas);
        Assert.Empty(_api.List<V1ReplicaSet>(Namespace));
        Assert.Empty(_api.List<V1Pod>(Namespace));
    }

    [Fact]
    public async Task A_stateful_set_gets_ordered_pods_and_bound_claims_that_outlive_it()
    {
        _api.Seed(
            new V1StorageClass
            {
                Metadata = new V1ObjectMeta
                {
                    Name = "local-path",
                    Annotations = new Dictionary<string, string>
                        { ["storageclass.kubernetes.io/is-default-class"] = "true" },
                },
                Provisioner = "fake",
            });
        await _client.AppsV1.CreateNamespacedStatefulSetAsync(StatefulSet(generation: 1), Namespace);

        var observed = await KubernetesWorkloadObservation.StatefulSetAsync(
            _client,
            "cache",
            Namespace,
            Identity,
            1,
            CancellationToken.None);
        var claims = _api.List<V1PersistentVolumeClaim>(Namespace);
        var pods = _api.List<V1Pod>(Namespace);
        var volumes = _api.List<V1PersistentVolume>();
        await _client.AppsV1.DeleteNamespacedStatefulSetAsync("cache", Namespace);
        var claimsAfterDelete = _api.List<V1PersistentVolumeClaim>(Namespace);
        await _client.CoreV1.DeleteNamespacedPersistentVolumeClaimAsync("data-cache-0", Namespace);

        var ready = Assert.IsType<ObservedWorkload>(observed);
        Assert.True(ready.Ready);
        Assert.Equal(["cache-0", "cache-1"], ready.Pods.Select(pod => pod.Name));
        Assert.Equal(["data-cache-0", "data-cache-1"], claims.Select(claim => claim.Metadata.Name));
        var podVolume = Assert.Single(pods[0].Spec.Volumes);
        Assert.Equal(("data", "data-cache-0"), (podVolume.Name, podVolume.PersistentVolumeClaim.ClaimName));
        Assert.All(claims, claim => Assert.Equal("Bound", claim.Status.Phase));
        Assert.All(claims, claim => Assert.Equal("local-path", claim.Spec.StorageClassName));
        Assert.Equal(
            claims.Select(claim => claim.Spec.VolumeName).Order(),
            volumes.Select(volume => volume.Metadata.Name));
        Assert.Empty(_api.List<V1Pod>(Namespace));
        Assert.Equal(2, claimsAfterDelete.Count);
        Assert.Equal(
            [claims[1].Spec.VolumeName],
            _api.List<V1PersistentVolume>().Select(volume => volume.Metadata.Name));
    }

    [Fact]
    public async Task The_delete_retention_policy_removes_claims_with_their_stateful_set()
    {
        var statefulSet = StatefulSet(generation: 1);
        statefulSet.Spec.PersistentVolumeClaimRetentionPolicy = new V1StatefulSetPersistentVolumeClaimRetentionPolicy
        {
            WhenDeleted = "Delete",
            WhenScaled = "Retain",
        };
        await _client.AppsV1.CreateNamespacedStatefulSetAsync(statefulSet, Namespace);
        var claims = _api.List<V1PersistentVolumeClaim>(Namespace);

        await _client.AppsV1.DeleteNamespacedStatefulSetAsync("cache", Namespace);

        Assert.Equal(2, claims.Count);
        Assert.All(claims, claim => Assert.Equal("StatefulSet", Assert.Single(claim.Metadata.OwnerReferences).Kind));
        Assert.Empty(_api.List<V1PersistentVolumeClaim>(Namespace));
        Assert.Empty(_api.List<V1PersistentVolume>());
    }

    [Fact]
    public async Task A_deleted_namespace_disappears_with_its_contents()
    {
        await _client.AppsV1.CreateNamespacedDeploymentAsync(Deployment(generation: 1, replicas: 1), Namespace);

        await _client.CoreV1.DeleteNamespaceAsync(Namespace);

        Assert.Null(_api.Get<V1Namespace>(null, Namespace));
        Assert.Empty(_api.List<V1Pod>());
        Assert.Empty(_api.List<V1Deployment>());
    }

    [Fact]
    public async Task A_container_that_fails_its_readiness_probe_keeps_the_workload_unready_with_a_warning()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace)
            .SimulateControllers(container => container.ReadinessProbe?.HttpGet?.Path != "/not-ready");
        using var client = api.CreateClient();
        var deployment = Deployment(generation: 1, replicas: 1);
        deployment.Spec.Template.Spec.Containers[0].ReadinessProbe = new V1Probe
        {
            HttpGet = new V1HTTPGetAction { Path = "/not-ready", Port = 80 },
        };

        await client.AppsV1.CreateNamespacedDeploymentAsync(deployment, Namespace);
        var observed = Assert.IsType<ObservedWorkload>(
            await KubernetesWorkloadObservation.DeploymentAsync(
                client,
                "api",
                Namespace,
                Identity,
                1,
                CancellationToken.None));

        Assert.False(observed.Ready);
        Assert.Equal(0, observed.ReadyReplicas);
        var pod = Assert.Single(observed.Pods);
        Assert.Equal("Running", pod.Phase);
        Assert.False(pod.Ready);
        Assert.Contains("ContainersNotReady", pod.Reasons);
        Assert.Equal("Unhealthy", Assert.Single(observed.Events).Reason);
    }

    [Fact]
    public async Task A_new_pod_logs_what_its_containers_write_with_tail_and_timestamps_applied()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace)
            .SimulateControllers(containerLog: container => $"{container.Name} one\n{container.Name} two\n");
        using var client = api.CreateClient();
        await client.AppsV1.CreateNamespacedDeploymentAsync(Deployment(generation: 1, replicas: 1), Namespace);
        var pod = Assert.Single(api.List<V1Pod>(Namespace)).Metadata.Name;

        using var whole = await client.CoreV1.ReadNamespacedPodLogAsync(pod, Namespace);
        using var tail = await client.CoreV1.ReadNamespacedPodLogAsync(pod, Namespace, tailLines: 1, timestamps: true);

        Assert.Equal("app one\napp two\n", await new StreamReader(whole).ReadToEndAsync());
        var line = (await new StreamReader(tail).ReadToEndAsync()).TrimEnd('\n');
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{9}Z app two$", line);
    }

    [Fact]
    public async Task A_followed_log_stays_open_until_its_pod_is_deleted()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace).SimulateControllers(containerLog: _ => "started\n");
        using var client = api.CreateClient();
        await client.AppsV1.CreateNamespacedDeploymentAsync(Deployment(generation: 1, replicas: 1), Namespace);
        var pod = Assert.Single(api.List<V1Pod>(Namespace)).Metadata.Name;
        await using var followed = await client.CoreV1.ReadNamespacedPodLogAsync(pod, Namespace, follow: true);
        using var reader = new StreamReader(followed);

        var first = await reader.ReadLineAsync();
        var pending = reader.ReadLineAsync();
        await Task.Delay(100);
        var openBeforeDelete = !pending.IsCompleted;
        await client.CoreV1.DeleteNamespacedPodAsync(pod, Namespace);

        Assert.Equal("started", first);
        Assert.True(openBeforeDelete);
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Without_simulation_nothing_reconciles()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();

        await client.AppsV1.CreateNamespacedDeploymentAsync(Deployment(generation: 1, replicas: 1), Namespace);

        Assert.Empty(api.List<V1ReplicaSet>(Namespace));
        Assert.Empty(api.List<V1Pod>(Namespace));
    }

    private async Task<ObservedWorkload> ObserveDeploymentAsync(long generation) => Assert.IsType<ObservedWorkload>(
        await KubernetesWorkloadObservation.DeploymentAsync(
            _client,
            "api",
            Namespace,
            Identity,
            generation,
            CancellationToken.None));

    private static V1Deployment Deployment(long generation, int replicas) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = "api",
            Labels = Identity.ToDictionary(),
            Annotations = new Dictionary<string, string> { [Key] = generation.ToString() },
        },
        Spec = new V1DeploymentSpec
        {
            Replicas = replicas,
            Selector = new V1LabelSelector { MatchLabels = Identity.ToDictionary() },
            Template = Template(generation),
        },
    };

    private static V1StatefulSet StatefulSet(long generation) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = "cache",
            Labels = Identity.ToDictionary(),
            Annotations = new Dictionary<string, string> { [Key] = generation.ToString() },
        },
        Spec = new V1StatefulSetSpec
        {
            Replicas = 2,
            ServiceName = "cache",
            Selector = new V1LabelSelector { MatchLabels = Identity.ToDictionary() },
            Template = Template(generation),
            VolumeClaimTemplates =
            [
                new V1PersistentVolumeClaim
                {
                    Metadata = new V1ObjectMeta { Name = "data" },
                    Spec = new V1PersistentVolumeClaimSpec
                    {
                        AccessModes = ["ReadWriteOnce"],
                        Resources = new V1VolumeResourceRequirements
                        {
                            Requests = new Dictionary<string, ResourceQuantity> { ["storage"] = new("1Gi") },
                        },
                    },
                },
            ],
        },
    };

    private static V1PodTemplateSpec Template(long generation) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Labels = Identity.ToDictionary(),
            Annotations = new Dictionary<string, string> { [Key] = generation.ToString() },
        },
        Spec = new V1PodSpec { Containers = [new V1Container { Name = "app", Image = "example.test/app:1" }] },
    };
}
