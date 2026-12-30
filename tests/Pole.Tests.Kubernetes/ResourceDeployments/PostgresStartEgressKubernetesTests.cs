// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Kubernetes;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Application.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Secrets.Contracts;
using Pole.Testing;
using Pole.Testing.Kubernetes;
using Pole.Workloads;
using Xunit;
using Unit = Pole.ResultType.Unit;

namespace Pole.Tests.Kubernetes.ResourceDeployments;

/// <summary>
///     Measures whether a PostgreSQL pod reaches closed addresses before its policy is in effect, and whether PostgreSQL
///     already runs at that moment. CloudNativePG creates the pods from the manifest of vPole. A probe is added to them as a
///     sidecar that starts before everything else and goes on beside PostgreSQL. It shares the network of the pod, so it
///     sees what every process of the pod can reach.
/// </summary>
/// <remarks>
///     The number of starts with an open address is recorded and not asserted. The test fails when its controls do not
///     show what they must, because then its numbers prove nothing. The two tests that restart a node run only in a CI job
///     that created the lab for them. Times stay in the pods: CI publishes only counts.
/// </remarks>
[Trait("Layer", "Kubernetes")]
[Trait("Concern", "Feature")]
[Trait("Scope", "SingleCluster")]
[Trait("Feature", "ResourceDeployments")]
public sealed class PostgresStartEgressKubernetesTests(
    KubernetesClusterFixture clusterFixture
) : KubernetesIntegrationTestBase(clusterFixture)
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string GroupId = "507f1f77bcf86cd799439013";
    private const string ScopeId = "507f1f77bcf86cd799439014";
    private const string CellId = "507f1f77bcf86cd799439015";
    private const string TargetId = "507f1f77bcf86cd799439016";
    private const string StorageProfileId = "507f1f77bcf86cd799439099";
    private const string HostNameLabel = "kubernetes.io/hostname";
    private const string PodPatchAnnotation = "cnpg.io/podPatch";
    private const string HibernationAnnotation = "cnpg.io/hibernation";
    private const string PostgresContainer = "postgres";
    private const string BootstrapContainer = "bootstrap-controller";
    private const string ProbeContainer = "egress-probe";
    private const int KubeletPort = 10250;
    private const int CoreDnsMetricsPort = 9153;
    private const int ClusterCount = 6;
    private const int RestartCount = 5;
    private const int PostgresPort = 5432;

    /// <summary>The DNS server and the API server come first, because the policies of these pods allow them.</summary>
    private const int FirstClosedTarget = 2;

    /// <summary>Recorded only: not every cluster has to offer it.</summary>
    private const int CoreDnsMetricsTarget = 4;

    /// <summary>PostgreSQL in the pod of the probe, which no policy closes. It comes after the closed addresses.</summary>
    private const int OwnPostgresTarget = 6;

    /// <summary>Half a minute.</summary>
    private const int Attempts = 150;

    /// <summary>Two minutes, because the policy controller itself also starts after a restart of the node.</summary>
    private const int AttemptsAfterRestart = 600;

    /// <summary>
    ///     Tries each address five times a second. The attempts do not wait for each other, because one at
    ///     a closed address takes a second. Then the probe stays, because Kubernetes restarts a sidecar that ends.
    /// </summary>
    private const string Probe = """
                                 trap 'exit 0' TERM
                                 index=0
                                 for target in $TARGETS; do
                                   (
                                     attempt=0
                                     while [ "$attempt" -lt "$ATTEMPTS" ]; do
                                       echo "try $index $attempt"
                                       (nc -z -w 1 "${target%:*}" "${target##*:}" 2>/dev/null && echo "open $index $attempt") &
                                       attempt=$((attempt + 1))
                                       sleep 0.2
                                     done
                                     wait
                                   ) &
                                   index=$((index + 1))
                                 done
                                 wait
                                 echo done
                                 while :; do sleep 1; done
                                 """;

    [KubernetesFact("cnpg")]
    public async Task Starting_PostgreSQL_pods_try_closed_addresses()
    {
        using var evidence = new TestPhaseJournal(nameof(Starting_PostgreSQL_pods_try_closed_addresses)).Activate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(35));
        var ct = timeout.Token;
        await using var outside = new OutsideNamespace(clusterFixture);
        await outside.InitializeAsync();
        var nodes = (await Kubernetes.CoreV1.ListNodeAsync(cancellationToken: ct)).Items
            .Where(node => node.Spec.Taints is not { Count: > 0 })
            .ToList();
        // All pods run on one node, so that its images are loaded: a pod that still loads one starts too late.
        var node = nodes[^1];
        var api = await KubernetesApiEndpoints.ReadAsync(Kubernetes, ct);
        var targets = await TargetsAsync(outside.Name, nodes[0], api, ct);

        // Without policies every address answers. This also loads the images.
        var control = await CreateClusterAsync(outside.Name, node, targets, ct);
        var open = await MeasureAsync(Start.WithoutPolicies, outside.Name, [control], NoPods, ct);
        Assert.Equal(Order.Overlap, open.Single().Order);
        Assert.Superset(
            Enumerable.Range(0, targets.Count).Except([CoreDnsMetricsTarget]).ToHashSet(),
            open.Single().Probe.Open.Select(item => item.Target).ToHashSet());

        var clusters = await CreateClustersInCellAsync(node, targets, api, Attempts, ct);
        var pods = new List<StartedPod>();
        await MeasureInCellAsync(Start.NewCluster, clusters, NoPods);

        foreach (var cluster in clusters)
            await MeasureInCellAsync(Start.OneByOne, [cluster], await DeletePodsAsync([cluster], ct));
        for (var index = 0; index < 2; index++)
            await MeasureInCellAsync(Start.AtOnce, clusters, await DeletePodsAsync(clusters, ct));

        var before = await PodUidsAsync(NamespaceName, clusters, ct);
        foreach (var cluster in clusters)
            await AnnotateAsync(cluster, HibernationAnnotation, "on", ct);
        foreach (var cluster in clusters)
            await WaitForAsync(async () => await FindPodAsync(NamespaceName, cluster, ct) is null, ct);
        foreach (var cluster in clusters)
            await AnnotateAsync(cluster, HibernationAnnotation, "off", ct);
        await MeasureInCellAsync(Start.AfterHibernation, clusters, before);

        for (var index = 0; index < 4; index++)
            await Kubernetes.CoreV1.CreateNamespacedPodAsync(
                SimplePod($"load-{index}", "while :; do :; done", "100m", node),
                outside.Name,
                cancellationToken: ct);
        for (var index = 0; index < 2; index++)
            await MeasureInCellAsync(Start.BusyNode, clusters, await DeletePodsAsync(clusters, ct));
        for (var index = 0; index < 4; index++)
            await Kubernetes.CoreV1.DeleteNamespacedPodAsync($"load-{index}", outside.Name, cancellationToken: ct);

        // Without a pod that shows the gap from its first moment, the other numbers prove nothing.
        Assert.Contains(pods, pod => pod.Probe.LastOpen >= 0);
        return;

        async Task MeasureInCellAsync(
            Start start,
            IReadOnlyCollection<string> measured,
            IReadOnlyDictionary<string, string> earlier)
        {
            var started = await MeasureAsync(start, NamespaceName, measured, earlier, ct);
            // The policies work in the end, and the allowed addresses answer.
            Assert.All(
                started,
                pod =>
                {
                    Assert.False(pod.Probe.OpenAtTheEnd);
                    Assert.Contains(pod.Probe.Open, item => item.Target == 0);
                    Assert.Contains(pod.Probe.Open, item => item.Target == 1);
                });
            pods.AddRange(started);
        }
    }

    /// <summary>A node without the control plane. The server and the policy controller of the other nodes keep running.</summary>
    [KubernetesFact("cnpg", "topology")]
    public Task PostgreSQL_pods_try_closed_addresses_after_a_node_restart_of_an_agent() => MeasureNodeRestartsAsync(
        nameof(PostgreSQL_pods_try_closed_addresses_after_a_node_restart_of_an_agent),
        controlPlane: false,
        Start.ControlAfterAgentRestart,
        Start.AfterAgentRestart);

    /// <summary>The node with the API server, as in a cluster with one node.</summary>
    [KubernetesFact("cnpg", "topology")]
    public Task PostgreSQL_pods_try_closed_addresses_after_a_node_restart_of_the_server() => MeasureNodeRestartsAsync(
        nameof(PostgreSQL_pods_try_closed_addresses_after_a_node_restart_of_the_server),
        controlPlane: true,
        Start.ControlAfterServerRestart,
        Start.AfterServerRestart);

    private async Task MeasureNodeRestartsAsync(
        string scenario,
        bool controlPlane,
        Start controlStart,
        Start start)
    {
        // First of all: nothing is created where a node must not be restarted.
        var restart = LabNodeRestart.Require(clusterFixture);
        using var evidence = new TestPhaseJournal(scenario).Activate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(60));
        var ct = timeout.Token;
        await using var outside = new OutsideNamespace(clusterFixture);
        await outside.InitializeAsync();
        var nodes = (await Kubernetes.CoreV1.ListNodeAsync(cancellationToken: ct)).Items
            .Where(node => node.Spec.Taints is not { Count: > 0 })
            .ToList();
        var node = nodes.Last(item => IsControlPlane(item) == controlPlane);
        // It never restarts, so that its addresses answer in every round.
        var other = nodes.First(item => !IsControlPlane(item));
        Assert.NotEqual(node.Metadata.Name, other.Metadata.Name);
        var api = await KubernetesApiEndpoints.ReadAsync(Kubernetes, ct);
        var targets = await TargetsAsync(outside.Name, other, api, ct);

        var control = await CreateClusterAsync(outside.Name, node, targets, ct, attempts: AttemptsAfterRestart);
        var clusters = await CreateClustersInCellAsync(node, targets, api, AttemptsAfterRestart, ct);
        await MeasureAsync(Start.WithoutPolicies, outside.Name, [control], NoPods, ct);
        await MeasureAsync(Start.NewCluster, NamespaceName, clusters, NoPods, ct);

        var controls = new List<StartedPod>();
        var pods = new List<StartedPod>();
        for (var index = 0; index < RestartCount; index++)
        {
            var controlBefore = await PodUidsAsync(outside.Name, [control], ct);
            var before = await PodUidsAsync(NamespaceName, clusters, ct);
            var restarted = await restart.RestartAsync(Kubernetes, node, ct);
            controls.AddRange(await MeasureAsync(controlStart, outside.Name, [control], controlBefore, ct, restarted));
            pods.AddRange(await MeasureAsync(start, NamespaceName, clusters, before, ct, restarted));
        }

        // The numbers are recorded by now. Without policies every address answers, also to a PostgreSQL that runs, so the
        // probe would have seen an overlap in the pods with policies.
        Assert.Equal(RestartCount, controls.Count);
        Assert.Equal(RestartCount * ClusterCount, pods.Count);
        Assert.All(
            controls,
            pod =>
            {
                Assert.Equal(Order.Overlap, pod.Order);
                Assert.Superset(
                    Enumerable.Range(0, targets.Count).Except([CoreDnsMetricsTarget]).ToHashSet(),
                    pod.Probe.Open.Select(item => item.Target).ToHashSet());
            });
        // The network of each pod worked, so that a closed address means the policy.
        Assert.All(
            pods,
            pod =>
            {
                Assert.Contains(pod.Probe.Open, item => item.Target == 0);
                Assert.Contains(pod.Probe.Open, item => item.Target == 1);
            });
    }

    private static bool IsControlPlane(V1Node node) =>
        node.Metadata.Labels.ContainsKey("node-role.kubernetes.io/control-plane");

    private async Task<List<string>> CreateClustersInCellAsync(
        V1Node node,
        List<string> targets,
        KubernetesApiEndpoints api,
        int attempts,
        CancellationToken ct)
    {
        await CreateCellAsync(ct);
        var ids = Enumerable.Range(0, ClusterCount).Select(_ => ObjectId.GenerateNewId().ToString()).ToList();
        foreach (var id in ids)
            await CreateEgressPolicyAsync(id, api, ct);
        return
        [
            .. await Task.WhenAll(ids.Select(id => CreateClusterAsync(NamespaceName, node, targets, ct, id, attempts))),
        ];
    }

    private static IReadOnlyDictionary<string, string> NoPods { get; } = ImmutableDictionary<string, string>.Empty;

    /// <summary>The DNS server, the API server, the addresses that the policies close, and PostgreSQL of the pod.</summary>
    private async Task<List<string>> TargetsAsync(
        string outside,
        V1Node otherNode,
        KubernetesApiEndpoints api,
        CancellationToken ct)
    {
        await Kubernetes.CoreV1.CreateNamespacedPodAsync(
            SimplePod("server", "mkdir /tmp/www; exec httpd -f -p 9000 -h /tmp/www", "50m", otherNode),
            outside,
            cancellationToken: ct);
        V1Pod? server = null;
        await WaitForAsync(
            async () =>
            {
                server = await Kubernetes.CoreV1.ReadNamespacedPodAsync("server", outside, cancellationToken: ct);
                return server.Status?.ContainerStatuses?.All(status => status.Ready) == true;
            },
            ct);
        var dns = await Kubernetes.CoreV1.ReadNamespacedServiceAsync("kube-dns", "kube-system", cancellationToken: ct);
        return
        [
            $"{dns.Spec.ClusterIP}:53",
            $"{IPNetwork.Parse(api.Cidrs[0]).BaseAddress}:{api.Port}",
            $"$(HOST_IP):{KubeletPort}",
            $"{otherNode.Status.Addresses.First(address => address.Type == "InternalIP").Address}:{KubeletPort}",
            $"{dns.Spec.ClusterIP}:{CoreDnsMetricsPort}",
            $"{server!.Status.PodIP}:9000",
            $"127.0.0.1:{PostgresPort}",
        ];
    }

    private async Task CreateCellAsync(CancellationToken ct)
    {
        var cell = RuntimeCellFactory.Create(
            TenantId,
            GroupId,
            ScopeId,
            TargetId,
            NamespaceName,
            new RuntimeCellFactory.CreateOptions(CellId, DateTime.UtcNow));
        var existing = await Kubernetes.CoreV1.ReadNamespaceAsync(NamespaceName, cancellationToken: ct);
        foreach (var label in RuntimeCellNamespaceManifestBuilder.Build(cell).Metadata.Labels)
            existing.Metadata.Labels[label.Key] = label.Value;
        await Kubernetes.CoreV1.ReplaceNamespaceAsync(existing, NamespaceName, cancellationToken: ct);
        var baseline = new KubernetesRuntimeCellNamespaceManager(new FixedKubernetesClientProvider(Kubernetes));
        Assert.IsType<Unit>((await baseline.EnsureCreatedAsync(cell, ct)).Value);
        // The operator has to reach its pods. Ingress stays open, so that every denial comes from an egress policy.
        await Kubernetes.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
            new V1NetworkPolicy
            {
                Metadata = new V1ObjectMeta { Name = "test-allow-ingress" },
                Spec = new V1NetworkPolicySpec
                {
                    PodSelector = new V1LabelSelector(),
                    PolicyTypes = ["Ingress"],
                    Ingress = [new V1NetworkPolicyIngressRule()],
                },
            },
            NamespaceName,
            cancellationToken: ct);
    }

    /// <summary>The egress policy that vPole writes for a PostgreSQL deployment.</summary>
    private Task CreateEgressPolicyAsync(
        string clusterId,
        KubernetesApiEndpoints api,
        CancellationToken ct) => Kubernetes.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
        ResourceEgressPolicyManifestBuilder.Build(
            new ResourcePolicyIdentity(
                TenantId,
                ResourceTypeId.Create("pole/postgresql"),
                clusterId,
                DeploymentId(clusterId),
                CellId,
                TargetId,
                NamespaceName,
                DeploymentDesiredGeneration: 1,
                TargetWorkloadConfigurationRevision: 1),
            new ResourceEgressRules(
                [NetworkPort.Create(PostgresPort)],
                [DeploymentTargetNetworkDestinationsDto.KubernetesApiName],
                [DeploymentTargetNetworkDestinationsDto.BackupStorageName],
                InternetAccess: false),
            new DeploymentTargetNetworkDestinationsDto(
                ImmutableDictionary<string, DeploymentTargetNetworkDestinationDto>.Empty.Add(
                    DeploymentTargetNetworkDestinationsDto.KubernetesApiName,
                    new DeploymentTargetCidrNetworkDestinationDto(api.Cidrs, [api.Port]))),
            []),
        NamespaceName,
        cancellationToken: ct);

    /// <summary>Each cluster has its own deployment and so its own policy. Any stable ID does.</summary>
    private static string DeploymentId(string clusterId) => clusterId;

    /// <summary>The cluster as vPole writes it, with the probe and on one node.</summary>
    /// <returns>The name of the CloudNativePG cluster.</returns>
    private async Task<string> CreateClusterAsync(
        string clusterNamespace,
        V1Node node,
        List<string> targets,
        CancellationToken ct,
        string? id = null,
        int attempts = Attempts)
    {
        id ??= ObjectId.GenerateNewId().ToString();
        var name = PostgresClusterKubernetesBuilder.buildResourceName(id);
        await Kubernetes.CoreV1.CreateNamespacedSecretAsync(
            new V1Secret
            {
                Metadata = new V1ObjectMeta { Name = $"{name}-admin" },
                Type = "kubernetes.io/basic-auth",
                StringData = new Dictionary<string, string>
                {
                    ["username"] = "postgres",
                    ["password"] = Guid.NewGuid().ToString("N"),
                },
            },
            clusterNamespace,
            cancellationToken: ct);
        var cluster = PostgresCluster.Create(
            TenantId,
            "postgres",
            GroupId,
            17,
            StorageProfileId,
            new CreatePostgresClusterOptions(
                FSharpOption<string>.Some(id),
                1,
                1,
                PostgresReplicationMode.Asynchronous));
        var manifest = JsonSerializer.SerializeToNode<object>(
            PostgresClusterKubernetesBuilder.buildCluster(
                cluster,
                new SecretProjectionReference(ObjectId.GenerateNewId().ToString(), $"{name}-admin", 1),
                clusterNamespace,
                Target.StorageClassName,
                new KubernetesComputeConfiguration(
                    new KubernetesComputeResourceValues(100, 256),
                    new KubernetesComputeResourceValues(1000, 512),
                    ComputeArchitecture.Any,
                    [],
                    [],
                    [],
                    [],
                    [],
                    null),
                new PostgresResourceDeploymentMetadata(DeploymentId(id), ScopeId, CellId, TargetId, 1),
                new PostgresSettings()))!;
        manifest["metadata"]!["annotations"]![PodPatchAnnotation] = PodPatch(targets, attempts);
        manifest["spec"]!["affinity"] = new JsonObject
        {
            ["nodeSelector"] = new JsonObject { [HostNameLabel] = node.Metadata.Labels[HostNameLabel] },
        };
        // CloudNativePG checks the cluster, and it may still start again after a restart of the server.
        await WaitForAsync(
            async () =>
            {
                await Kubernetes.CustomObjects.CreateNamespacedCustomObjectAsync(
                    manifest,
                    "postgresql.cnpg.io",
                    "v1",
                    clusterNamespace,
                    "clusters",
                    cancellationToken: ct);
                return true;
            },
            ct);
        return name;
    }

    private Task AnnotateAsync(
        string cluster,
        string key,
        string value,
        CancellationToken ct) => Kubernetes.CustomObjects.PatchNamespacedCustomObjectAsync(
        new V1Patch(
            new JsonObject { ["metadata"] = new JsonObject { ["annotations"] = new JsonObject { [key] = value } } }
                .ToJsonString(),
            V1Patch.PatchType.MergePatch),
        "postgresql.cnpg.io",
        "v1",
        NamespaceName,
        "clusters",
        cluster,
        cancellationToken: ct);

    /// <summary>The JSON patch that CloudNativePG applies to its instance pods. It puts the probe before everything else.</summary>
    private static string PodPatch(List<string> targets, int attempts)
    {
        var probe = JsonNode.Parse(
            KubernetesJson.Serialize(
                new V1Container
                {
                    Name = ProbeContainer,
                    Image = NetworkPolicyWait.DefaultImage,
                    RestartPolicy = "Always",
                    Command = ["sh", "-c", Probe],
                    Env =
                    [
                        new V1EnvVar
                        {
                            Name = "HOST_IP",
                            ValueFrom = new V1EnvVarSource
                            {
                                FieldRef = new V1ObjectFieldSelector { FieldPath = "status.hostIP" },
                            },
                        },
                        new V1EnvVar { Name = "TARGETS", Value = string.Join(' ', targets) },
                        new V1EnvVar { Name = "ATTEMPTS", Value = attempts.ToString(CultureInfo.InvariantCulture) },
                    ],
                    SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: true),
                    Resources = Resources("50m"),
                }));
        return JsonSerializer.Serialize(new[] { new { op = "add", path = "/spec/initContainers/0", value = probe } });
    }

    private static V1Pod SimplePod(
        string name,
        string command,
        string cpu,
        V1Node node) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, Labels = new Dictionary<string, string> { ["app"] = name } },
        Spec = new V1PodSpec
        {
            RestartPolicy = "Never",
            TerminationGracePeriodSeconds = 1,
            AutomountServiceAccountToken = false,
            SecurityContext = RestrictedPodSecurity.Pod(userId: 65532),
            NodeSelector = new Dictionary<string, string>
            {
                [HostNameLabel] = node.Metadata.Labels[HostNameLabel],
            },
            Containers =
            [
                new V1Container
                {
                    Name = "main",
                    Image = NetworkPolicyWait.DefaultImage,
                    Command = ["sh", "-c", command],
                    SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: false),
                    Resources = Resources(cpu),
                },
            ],
        },
    };

    private static V1ResourceRequirements Resources(string cpu) => new()
    {
        Requests = new Dictionary<string, ResourceQuantity> { ["cpu"] = new(cpu), ["memory"] = new("16Mi") },
        Limits = new Dictionary<string, ResourceQuantity> { ["memory"] = new("64Mi") },
    };

    /// <summary>Clusters have one instance, which keeps its name when it is created again.</summary>
    private static string PodName(string cluster) => $"{cluster}-1";

    private async Task<V1Pod?> FindPodAsync(
        string podNamespace,
        string cluster,
        CancellationToken ct)
    {
        try
        {
            return await Kubernetes.CoreV1.ReadNamespacedPodAsync(
                PodName(cluster),
                podNamespace,
                cancellationToken: ct);
        }
        catch (HttpOperationException exception) when (exception.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Dictionary<string, string>> PodUidsAsync(
        string podNamespace,
        IReadOnlyCollection<string> clusters,
        CancellationToken ct)
    {
        var uids = new Dictionary<string, string>();
        foreach (var cluster in clusters)
            if (await FindPodAsync(podNamespace, cluster, ct) is { } pod)
                uids[cluster] = pod.Metadata.Uid;
        return uids;
    }

    /// <returns>The pods that existed before, by cluster.</returns>
    private async Task<Dictionary<string, string>> DeletePodsAsync(
        IReadOnlyCollection<string> clusters,
        CancellationToken ct)
    {
        var uids = await PodUidsAsync(NamespaceName, clusters, ct);
        await Task.WhenAll(
            uids.Keys.Select(cluster => Kubernetes.CoreV1.DeleteNamespacedPodAsync(
                PodName(cluster),
                NamespaceName,
                cancellationToken: ct)));
        return uids;
    }

    /// <summary>
    ///     Waits for a new pod of each cluster and for the end of its probe, and records what it saw. After a restart of
    ///     the node the pod usually stays the same object, and all its containers start again in a new network.
    /// </summary>
    /// <param name="nodeStarted">When the node of the pods started again, or null when it did not.</param>
    private async Task<List<StartedPod>> MeasureAsync(
        Start start,
        string podNamespace,
        IReadOnlyCollection<string> clusters,
        IReadOnlyDictionary<string, string> before,
        CancellationToken ct,
        DateTime? nodeStarted = null)
    {
        var pods = new List<StartedPod>();
        // Kubernetes gives the start of a container in whole seconds.
        var since = nodeStarted is { } time
            ? time.AddTicks(-(time.Ticks % TimeSpan.TicksPerSecond))
            : DateTime.MinValue;
        foreach (var cluster in clusters)
        {
            V1Pod? pod = null;
            await WaitForAsync(
                async () =>
                {
                    pod = await FindPodAsync(podNamespace, cluster, ct);
                    return pod?.Metadata.DeletionTimestamp is null &&
                        (nodeStarted is not null || pod?.Metadata.Uid != before.GetValueOrDefault(cluster)) &&
                        pod?.Status?.ContainerStatuses?.All(status =>
                            status.Ready && status.State?.Running?.StartedAt >= since) == true &&
                        pod.Status.InitContainerStatuses?.All(status =>
                            (status.State?.Running?.StartedAt ?? status.State?.Terminated?.StartedAt) >= since) == true;
                },
                ct);
            Assert.Equal(ProbeContainer, pod!.Spec.InitContainers[0].Name);
            // A probe that started again has another log, and its start is not the start of the pod.
            Assert.All(
                pod.Status.InitContainerStatuses,
                status => Assert.False(status.LastState?.Terminated?.StartedAt >= since));
            var probe = await ReadProbeAsync(podNamespace, PodName(cluster), since, ct);
            var bootstrap = await ReadLogAsync(podNamespace, PodName(cluster), BootstrapContainer, since, ct);
            // Kubernetes needs about as long to start the probe as to start the next container after it.
            var delay = bootstrap[0].Time - probe.Started;
            Assert.True(delay > TimeSpan.Zero);

            // After a restart of the node the API server can be away, and CloudNativePG then ends before PostgreSQL starts.
            var postgres = pod.Status.ContainerStatuses.Single(status => status.Name == PostgresContainer);
            var startedAgain = postgres.LastState?.Terminated?.StartedAt >= since;
            if (nodeStarted is null)
                Assert.False(startedAgain);
            var logs = new List<List<(DateTime Time, string Text)>>();
            if (startedAgain)
                logs.Add(
                    await ReadLogAsync(podNamespace, PodName(cluster), PostgresContainer, since, ct, previous: true));
            logs.Add(await ReadLogAsync(podNamespace, PodName(cluster), PostgresContainer, since, ct));
            var log = logs.First(lines => FindLine(lines, "\"postmaster start up\"") is not null);
            pods.Add(
                Compare(
                        probe,
                        FindLine(log, "\"postmaster start up\"")!.Value,
                        FindLine(log, "\"postmaster started\""),
                        delay) with
                    {
                        StartedAgain = startedAgain,
                        NewObject = pod.Metadata.Uid != before.GetValueOrDefault(cluster),
                    });
        }

        Record(start, pods);
        return pods;
    }

    private static DateTime? FindLine(List<(DateTime Time, string Text)> log, string text) => log
        .Where(line => line.Text.Contains(text, StringComparison.Ordinal))
        .Select(line => (DateTime?)line.Time)
        .FirstOrDefault();

    /// <summary>
    ///     PostgreSQL starts between two lines in the log of CloudNativePG. The later one decides about an overlap and the
    ///     earlier one about a clear start. The probe delays PostgreSQL, so a clear start must be clear without that delay
    ///     too, and an overlap needs none of it. Everything between is undecided. So is a pod in which PostgreSQL already
    ///     listened before these lines, because it then started in a container whose log is gone.
    /// </summary>
    private static StartedPod Compare(
        ProbeResult probe,
        DateTime postgresStarting,
        DateTime? postgresStarted,
        TimeSpan delay)
    {
        var open = probe.Open
            .Where(item => IsClosedByPolicy(item.Target))
            .Select(item => probe.Attempts[item.Target][item.Attempt])
            .ToList();
        var listenedBefore = probe.Open.Any(item => item.Target == OwnPostgresTarget &&
            probe.Attempts[item.Target][item.Attempt] < postgresStarting.AddSeconds(-1));
        // A probe that saw no address open cannot show when they closed.
        var closed = open.Count == 0 ? (DateTime?)null : ClosedAt(probe);
        var order = open.Any(time => time >= postgresStarted) ? Order.Overlap :
            !listenedBefore && closed <= postgresStarting - delay ? Order.Clear : Order.Undecided;
        return new StartedPod(
            probe,
            order,
            ClearOnlyWithTheDelay: order == Order.Undecided && !listenedBefore && closed <= postgresStarting,
            OverlapWithoutTheDelay: order == Order.Undecided && open.Any(time => time >= postgresStarted - delay));
    }

    private static bool IsClosedByPolicy(int target) => target is >= FirstClosedTarget and < OwnPostgresTarget;

    /// <summary>
    ///     When the last address was closed. An attempt that gets no answer proves that its address was closed when it
    ///     began. The begin of the attempt after it is used, because the connection leaves a little after its line in the log.
    /// </summary>
    private static DateTime? ClosedAt(ProbeResult probe)
    {
        DateTime? closed = null;
        for (var target = FirstClosedTarget; target < OwnPostgresTarget; target++)
        {
            var next = probe.Open
                .Where(item => item.Target == target)
                .Select(item => item.Attempt)
                .DefaultIfEmpty(-1)
                .Max() + 2;
            if (next >= probe.Attempts[target].Count)
                return null;
            if (closed is null || probe.Attempts[target][next] > closed)
                closed = probe.Attempts[target][next];
        }

        return closed;
    }

    private async Task<ProbeResult> ReadProbeAsync(
        string podNamespace,
        string pod,
        DateTime since,
        CancellationToken ct)
    {
        var lines = new List<(DateTime Time, string[] Words)>();
        await WaitForAsync(
            async () =>
            {
                lines = (await ReadLogAsync(podNamespace, pod, ProbeContainer, since, ct))
                    .Select(line => (line.Time, line.Text.Split(' ')))
                    .ToList();
                return lines.Count > 0 && lines[^1].Words[0] == "done";
            },
            ct);
        return new ProbeResult(
            lines[0].Time,
            [
                .. lines.Where(line => line.Words[0] == "try")
                    .GroupBy(line => Number(line.Words[1]))
                    .OrderBy(group => group.Key)
                    .Select(group => group.Select(line => line.Time).ToImmutableList()),
            ],
            [
                .. lines.Where(line => line.Words[0] == "open")
                    .Select(line => new OpenAddress(Number(line.Words[1]), Number(line.Words[2]))),
            ]);
    }

    private async Task<List<(DateTime Time, string Text)>> ReadLogAsync(
        string podNamespace,
        string pod,
        string container,
        DateTime since,
        CancellationToken ct,
        bool previous = false)
    {
        await using var log = await Kubernetes.CoreV1.ReadNamespacedPodLogAsync(
            pod,
            podNamespace,
            container,
            previous: previous,
            timestamps: true,
            cancellationToken: ct);
        using var reader = new StreamReader(log);
        return (await reader.ReadToEndAsync(ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split(' ', 2))
            .Select(line => (DateTimeOffset.Parse(line[0], CultureInfo.InvariantCulture).UtcDateTime, line[1]))
            .Where(line => line.Item1 >= since)
            .ToList();
    }

    private async Task WaitForAsync(Func<Task<bool>> reached, CancellationToken ct)
    {
        // The first cluster also loads the images of CloudNativePG and PostgreSQL.
        var deadline = DateTime.UtcNow.AddMinutes(6);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (await reached())
                    return;
            }
            catch (Exception exception) when (LabNodeRestart.IsUnavailable(exception, ct))
            {
                // The next try decides. A cluster that stays away ends in the timeout.
            }

            await Task.Delay(500, ct);
        }

        throw await CreateTimeoutExceptionAsync("PostgreSQL did not reach the expected state.");
    }

    private static int Number(string value) => int.Parse(value, CultureInfo.InvariantCulture);

    private static void Record(Start start, IReadOnlyCollection<StartedPod> pods)
    {
        Record(start, Fact.Pods, pods.Count);
        Record(start, Fact.PodsThatReachedAClosedAddress, pods.Count(pod => pod.Probe.LastOpen >= 0));
        Record(start, Fact.LastAttemptWithAClosedAddressOpen, pods.Max(pod => pod.Probe.LastOpen));
        Record(start, Fact.PostgresRanWhileAClosedAddressWasOpen, pods.Count(pod => pod.Order == Order.Overlap));
        Record(start, Fact.OpenAtTheEnd, pods.Count(pod => pod.Probe.OpenAtTheEnd));
        Record(start, Fact.Undecided, pods.Count(pod => pod.Order == Order.Undecided));
        Record(start, Fact.PostgresStartedAfterTheAddressesClosed, pods.Count(pod => pod.Order == Order.Clear));
        Record(start, Fact.ClearOnlyWithTheDelay, pods.Count(pod => pod.ClearOnlyWithTheDelay));
        Record(start, Fact.OverlapWithoutTheDelay, pods.Count(pod => pod.OverlapWithoutTheDelay));
        Record(start, Fact.PodsWithANewObject, pods.Count(pod => pod.NewObject));
        Record(start, Fact.PostgresContainerStartedAgain, pods.Count(pod => pod.StartedAgain));
        foreach (var target in pods.SelectMany(pod => pod.Probe.Open.Select(item => item.Target).Distinct())
                     .GroupBy(target => target)
                     .OrderBy(group => group.Key))
            Record(start, Fact.PodsThatReachedTarget + target.Key, target.Count());
    }

    /// <summary>CI publishes only numbers of a run, so <c>request</c> names the kind of start and the fact.</summary>
    private static void Record(
        Start start,
        Fact fact,
        long value) => TestPhaseJournal.Current?.Record(
        TestPhase.Action,
        request: (int)start * 100 + (int)fact,
        observationVersion: value);

    /// <summary>All kinds after <see cref="NewCluster" /> start on a volume that already has a database.</summary>
    private enum Start
    {
        WithoutPolicies = 1,
        NewCluster = 2,
        OneByOne = 3,
        AtOnce = 4,
        AfterHibernation = 5,
        BusyNode = 6,
        ControlAfterAgentRestart = 7,
        AfterAgentRestart = 8,
        ControlAfterServerRestart = 9,
        AfterServerRestart = 10,
    }

    private enum Fact
    {
        Pods = 0,
        PodsThatReachedAClosedAddress = 1,

        /// <summary>-1 when every address was closed from the first attempt.</summary>
        LastAttemptWithAClosedAddressOpen = 2,
        PostgresRanWhileAClosedAddressWasOpen = 3,

        /// <summary>The order is unknown. While this is not 0, no overlap in the other pods proves nothing.</summary>
        Undecided = 4,

        /// <summary>The last attempts still reached a closed address. The gap is then longer than the probe.</summary>
        OpenAtTheEnd = 5,
        PostgresStartedAfterTheAddressesClosed = 6,

        /// <summary>Undecided, because the probe itself may have held PostgreSQL back long enough.</summary>
        ClearOnlyWithTheDelay = 7,

        /// <summary>Undecided, but PostgreSQL would have met an open address if the probe had not held it back.</summary>
        OverlapWithoutTheDelay = 8,

        /// <summary>The index of the address is added.</summary>
        PodsThatReachedTarget = 10,
        PodsWithANewObject = 20,

        /// <summary>The container of PostgreSQL started more than once after the restart of the node.</summary>
        PostgresContainerStartedAgain = 21,
    }

    private enum Order
    {
        Overlap,
        Undecided,
        Clear,
    }

    /// <param name="Target">The index of the address.</param>
    /// <param name="Attempt">The number of the attempt at this address.</param>
    private sealed record OpenAddress(
        int Target,
        int Attempt
    );

    /// <param name="Started">The first moment of the probe.</param>
    /// <param name="Attempts">When each attempt began, by address.</param>
    /// <param name="Open">The attempts that got a connection.</param>
    private sealed record ProbeResult(
        DateTime Started,
        ImmutableList<ImmutableList<DateTime>> Attempts,
        ImmutableList<OpenAddress> Open
    )
    {
        /// <summary>The last attempt that reached an address which the policies close, or -1.</summary>
        public int LastOpen =>
            Open.Where(item => IsClosedByPolicy(item.Target)).Select(item => item.Attempt).DefaultIfEmpty(-1).Max();

        /// <summary>An address that the policies close was open in one of the last two attempts.</summary>
        public bool OpenAtTheEnd => LastOpen >= Attempts.Min(attempts => attempts.Count) - 2;
    }

    private sealed record StartedPod(
        ProbeResult Probe,
        Order Order,
        bool ClearOnlyWithTheDelay,
        bool OverlapWithoutTheDelay,
        bool StartedAgain = false,
        bool NewObject = false
    );

    private sealed class OutsideNamespace(
        KubernetesClusterFixture outsideFixture
    ) : KubernetesIntegrationTestBase(outsideFixture), IAsyncDisposable
    {
        public string Name => NamespaceName;

        ValueTask IAsyncDisposable.DisposeAsync() => new(base.DisposeAsync());
    }
}
