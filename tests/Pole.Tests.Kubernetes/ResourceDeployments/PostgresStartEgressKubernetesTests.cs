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
///     already runs at that moment. CloudNativePG creates the pods from the manifest of vPole. A probe container is added
///     to them. It shares their network, so it sees what every process of the pod can reach.
/// </summary>
/// <remarks>
///     The number of starts with an open address is recorded and not asserted. The test fails when its controls do not
///     show what they must, because then its numbers prove nothing. Times stay in the pods: CI publishes only counts.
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
    private const string BesidePostgres = "probe-beside-postgres";
    private const string BeforePostgres = "probe-before-postgres";
    private const int KubeletPort = 10250;
    private const int CoreDnsMetricsPort = 9153;
    private const int ClusterCount = 6;

    /// <summary>The DNS server and the API server come first, because the policies of these pods allow them.</summary>
    private const int FirstClosedTarget = 2;

    /// <summary>Recorded only: not every cluster has to offer it.</summary>
    private const int CoreDnsMetricsTarget = 4;

    /// <summary>
    ///     Tries every address at the same moment, again and again. Beside PostgreSQL it must not end, because
    ///     CloudNativePG restarts a pod whose container ends.
    /// </summary>
    private const string Probe = """
                                 trap 'exit 0' TERM
                                 end=$(($(date +%s) + SECONDS_TO_TRY))
                                 round=0
                                 while [ "$(date +%s)" -lt "$end" ]; do
                                   round=$((round + 1))
                                   echo "round $round"
                                   index=0
                                   for target in $TARGETS; do
                                     (nc -z -w 1 "${target%:*}" "${target##*:}" 2>/dev/null && echo "open $index $round") &
                                     index=$((index + 1))
                                   done
                                   wait
                                   sleep 0.2
                                 done
                                 echo "done $round"
                                 while [ "$STAY" = yes ]; do sleep 1; done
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
        Assert.Superset(
            Enumerable.Range(0, targets.Count).Except([CoreDnsMetricsTarget]).ToHashSet(),
            open.Single().Open.Select(item => item.Target).ToHashSet());

        await CreateCellAsync(ct);
        var ids = Enumerable.Range(0, ClusterCount).Select(_ => ObjectId.GenerateNewId().ToString()).ToList();
        foreach (var id in ids)
            await CreateEgressPolicyAsync(id, api, ct);
        var clusters = (await Task.WhenAll(ids.Select(id => CreateClusterAsync(NamespaceName, node, targets, ct, id))))
            .ToList();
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

        // An init container that comes first sees the pod from its first moment, and holds PostgreSQL back meanwhile.
        before = await PodUidsAsync(NamespaceName, clusters, ct);
        var patch = PodPatch(targets, probeBeforePostgres: true);
        foreach (var cluster in clusters)
            await AnnotateAsync(cluster, PodPatchAnnotation, patch, ct);
        var restarted = await RestartedByPatchAsync(clusters, before, ct);
        Record(Start.HeldBack, Fact.PodsRestartedByAChangedPatch, restarted.Count);
        await DeletePodsAsync([.. clusters.Except(restarted)], ct);
        var held = await MeasureInCellAsync(Start.HeldBack, clusters, before);
        // Without a pod that shows the gap from its first moment, the other numbers prove nothing.
        var first = await ReadProbesAsync(NamespaceName, held.Select(pod => pod.Name), BeforePostgres, ct);
        Record(Start.FirstMoment, first);
        Assert.Contains(first, probe => probe.Open.Any(item => item.Target >= FirstClosedTarget));
        Assert.All(held, pod => Assert.True(pod.HeldBack));
        return;

        async Task<List<StartedPod>> MeasureInCellAsync(
            Start start,
            IReadOnlyCollection<string> measured,
            IReadOnlyDictionary<string, string> earlier)
        {
            var pods = await MeasureAsync(start, NamespaceName, measured, earlier, ct);
            // The policies work in the end, and the allowed addresses answer.
            Assert.All(
                pods,
                pod =>
                {
                    Assert.DoesNotContain(
                        pod.Open,
                        item => item.Target >= FirstClosedTarget && item.Round == pod.Rounds);
                    Assert.Contains(pod.Open, item => item.Target == 0);
                    Assert.Contains(pod.Open, item => item.Target == 1);
                });
            return pods;
        }
    }

    private static IReadOnlyDictionary<string, string> NoPods { get; } = ImmutableDictionary<string, string>.Empty;

    /// <summary>The DNS server, the API server, and then only addresses that the policies close.</summary>
    private async Task<List<string>> TargetsAsync(
        string outside,
        V1Node otherNode,
        KubernetesApiEndpoints api,
        CancellationToken ct)
    {
        await Kubernetes.CoreV1.CreateNamespacedPodAsync(
            SimplePod("server", "mkdir /tmp/www; exec httpd -f -p 9000 -h /tmp/www", "50m", node: null),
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
                [NetworkPort.Create(5432)],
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
        string? id = null)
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
        manifest["metadata"]!["annotations"]![PodPatchAnnotation] = PodPatch(targets, probeBeforePostgres: false);
        manifest["spec"]!["affinity"] = new JsonObject
        {
            ["nodeSelector"] = new JsonObject { [HostNameLabel] = node.Metadata.Labels[HostNameLabel] },
        };
        await Kubernetes.CustomObjects.CreateNamespacedCustomObjectAsync(
            manifest,
            "postgresql.cnpg.io",
            "v1",
            clusterNamespace,
            "clusters",
            cancellationToken: ct);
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

    /// <summary>
    ///     The JSON patch that CloudNativePG applies to its instance pods. The container beside PostgreSQL comes last, so it
    ///     does not delay the start of PostgreSQL.
    /// </summary>
    private static string PodPatch(List<string> targets, bool probeBeforePostgres)
    {
        var operations = new List<object>
        {
            new { op = "add", path = "/spec/containers/-", value = ToJson(BesidePostgres, 15, stay: true) },
        };
        if (probeBeforePostgres)
            operations.Add(
                new { op = "add", path = "/spec/initContainers/0", value = ToJson(BeforePostgres, 10, stay: false) });
        return JsonSerializer.Serialize(operations);

        JsonNode ToJson(
            string name,
            int seconds,
            bool stay) => JsonNode.Parse(
            KubernetesJson.Serialize(
                new V1Container
                {
                    Name = name,
                    Image = NetworkPolicyWait.DefaultImage,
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
                        new V1EnvVar
                        {
                            Name = "SECONDS_TO_TRY",
                            Value = seconds.ToString(CultureInfo.InvariantCulture),
                        },
                        new V1EnvVar { Name = "STAY", Value = stay ? "yes" : "no" },
                    ],
                    SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: true),
                    Resources = Resources("10m"),
                }))!;
    }

    private static V1Pod SimplePod(
        string name,
        string command,
        string cpu,
        V1Node? node) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, Labels = new Dictionary<string, string> { ["app"] = name } },
        Spec = new V1PodSpec
        {
            RestartPolicy = "Never",
            TerminationGracePeriodSeconds = 1,
            AutomountServiceAccountToken = false,
            SecurityContext = RestrictedPodSecurity.Pod(userId: 65532),
            NodeSelector = node is null
                ? null
                : new Dictionary<string, string> { [HostNameLabel] = node.Metadata.Labels[HostNameLabel] },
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

    /// <summary>Whether CloudNativePG replaces the pods itself. Its documentation and its code disagree.</summary>
    private async Task<List<string>> RestartedByPatchAsync(
        IReadOnlyCollection<string> clusters,
        IReadOnlyDictionary<string, string> before,
        CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(60), ct);
        var now = await PodUidsAsync(NamespaceName, clusters, ct);
        return [.. clusters.Where(cluster => !now.TryGetValue(cluster, out var uid) || uid != before[cluster])];
    }

    /// <summary>Waits for a new pod of each cluster and for the end of its probe, and records what it saw.</summary>
    private async Task<List<StartedPod>> MeasureAsync(
        Start start,
        string podNamespace,
        IReadOnlyCollection<string> clusters,
        IReadOnlyDictionary<string, string> before,
        CancellationToken ct)
    {
        var pods = new List<StartedPod>();
        foreach (var cluster in clusters)
        {
            V1Pod? pod = null;
            await WaitForAsync(
                async () =>
                {
                    pod = await FindPodAsync(podNamespace, cluster, ct);
                    return pod?.Metadata.DeletionTimestamp is null &&
                        pod?.Metadata.Uid != before.GetValueOrDefault(cluster) &&
                        pod?.Status?.ContainerStatuses?.All(status => status.Ready) == true;
                },
                ct);
            var probe = (await ReadProbesAsync(podNamespace, [PodName(cluster)], BesidePostgres, ct)).Single();
            var log = await ReadLogAsync(podNamespace, PodName(cluster), PostgresContainer, ct);
            var starting = log.First(line => line.Text.Contains("\"postmaster start up\"", StringComparison.Ordinal));
            var started = log.First(line => line.Text.Contains("\"postmaster started\"", StringComparison.Ordinal));
            // A container that started again has another log, and its start is not the start of the pod.
            Assert.All(pod!.Status.ContainerStatuses, status => Assert.Equal(0, status.RestartCount));
            pods.Add(
                new StartedPod(
                    PodName(cluster),
                    probe.Open,
                    probe.Rounds,
                    Compare(probe, starting.Time, started.Time),
                    HeldBack(pod, starting.Time)));
        }

        Record(start, pods);
        Record(start, Fact.PostgresRanWhileAClosedAddressWasOpen, pods.Count(pod => pod.Order == Order.Overlap));
        Record(start, Fact.Undecided, pods.Count(pod => pod.Order == Order.Undecided));
        Record(start, Fact.PostgresStartedAfterAClosedRound, pods.Count(pod => pod.Order == Order.Clear));
        return pods;
    }

    /// <summary>
    ///     PostgreSQL starts between two lines in the log of CloudNativePG. The later one decides about an overlap and the
    ///     earlier one about a clear start, so an unknown order counts as undecided.
    /// </summary>
    private static Order Compare(
        ProbeResult probe,
        DateTime postgresStarting,
        DateTime postgresStarted)
    {
        var open = probe.Open.Where(item => item.Target >= FirstClosedTarget).ToList();
        if (open.Any(item => item.Time >= postgresStarted))
            return Order.Overlap;
        // The first round without an open address. The next round begins after all its answers.
        var closed = open.Select(item => item.Round).DefaultIfEmpty().Max() + 1;
        return closed < probe.Rounds && probe.RoundStarts[closed] <= postgresStarting ? Order.Clear : Order.Undecided;
    }

    /// <summary>Whether an init container of the test ran first and PostgreSQL started after its end.</summary>
    private static bool HeldBack(V1Pod pod, DateTime postgresStarted)
    {
        var first = pod.Spec.InitContainers[0];
        return first.Name == BeforePostgres &&
            pod.Status.InitContainerStatuses.Single(status => status.Name == BeforePostgres).State.Terminated is
                { FinishedAt: { } finished } && finished.ToUniversalTime() <= postgresStarted;
    }

    private async Task<List<ProbeResult>> ReadProbesAsync(
        string podNamespace,
        IEnumerable<string> pods,
        string container,
        CancellationToken ct)
    {
        var results = new List<ProbeResult>();
        foreach (var pod in pods)
        {
            var lines = new List<(DateTime Time, string[] Words)>();
            await WaitForAsync(
                async () =>
                {
                    lines = (await ReadLogAsync(podNamespace, pod, container, ct))
                        .Select(line => (line.Time, line.Text.Split(' ')))
                        .ToList();
                    return lines.Count > 0 && lines[^1].Words[0] == "done";
                },
                ct);
            results.Add(
                new ProbeResult(
                    [.. lines.Where(line => line.Words[0] == "round").Select(line => line.Time)],
                    [
                        .. lines.Where(line => line.Words[0] == "open")
                            .Select(line => new OpenAddress(line.Time, Number(line.Words[1]), Number(line.Words[2]))),
                    ],
                    Number(lines[^1].Words[1])));
        }

        return results;
    }

    private async Task<List<(DateTime Time, string Text)>> ReadLogAsync(
        string podNamespace,
        string pod,
        string container,
        CancellationToken ct)
    {
        await using var log = await Kubernetes.CoreV1.ReadNamespacedPodLogAsync(
            pod,
            podNamespace,
            container,
            timestamps: true,
            cancellationToken: ct);
        using var reader = new StreamReader(log);
        return (await reader.ReadToEndAsync(ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split(' ', 2))
            .Select(line => (DateTimeOffset.Parse(line[0], CultureInfo.InvariantCulture).UtcDateTime, line[1]))
            .ToList();
    }

    private async Task WaitForAsync(Func<Task<bool>> reached, CancellationToken ct)
    {
        // The first cluster also loads the images of CloudNativePG and PostgreSQL.
        var deadline = DateTime.UtcNow.AddMinutes(6);
        while (DateTime.UtcNow < deadline)
        {
            if (await reached())
                return;
            await Task.Delay(500, ct);
        }

        throw await CreateTimeoutExceptionAsync("PostgreSQL did not reach the expected state.");
    }

    private static int Number(string value) => int.Parse(value, CultureInfo.InvariantCulture);

    private static void Record(Start start, IReadOnlyCollection<IProbed> pods)
    {
        Record(start, Fact.Pods, pods.Count);
        Record(start, Fact.PodsThatReachedAClosedAddress, pods.Count(pod => pod.ReachedClosedAddress));
        Record(
            start,
            Fact.LastRoundWithAClosedAddressOpen,
            pods.SelectMany(pod => pod.Open)
                .Where(item => item.Target >= FirstClosedTarget)
                .Select(item => item.Round)
                .DefaultIfEmpty()
                .Max());
        foreach (var target in pods.SelectMany(pod => pod.Open.Select(item => item.Target).Distinct())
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

        /// <summary>The probe that comes before everything else in the pod.</summary>
        FirstMoment = 7,

        /// <summary>The same pods, seen from beside PostgreSQL, which started after that probe.</summary>
        HeldBack = 8,
    }

    private enum Fact
    {
        Pods = 0,
        PodsThatReachedAClosedAddress = 1,
        LastRoundWithAClosedAddressOpen = 2,
        PostgresRanWhileAClosedAddressWasOpen = 3,

        /// <summary>The order is unknown. While this is not 0, no overlap in the other pods proves nothing.</summary>
        Undecided = 4,
        PodsRestartedByAChangedPatch = 5,

        /// <summary>A whole round of the probe found every address closed before PostgreSQL started.</summary>
        PostgresStartedAfterAClosedRound = 6,

        /// <summary>The index of the address is added.</summary>
        PodsThatReachedTarget = 10,
    }

    private enum Order
    {
        Overlap,
        Undecided,
        Clear,
    }

    private interface IProbed
    {
        ImmutableList<OpenAddress> Open { get; }
        bool ReachedClosedAddress => Open.Any(item => item.Target >= FirstClosedTarget);
    }

    private sealed record OpenAddress(
        DateTime Time,
        int Target,
        int Round
    );

    private sealed record ProbeResult(
        ImmutableList<DateTime> RoundStarts,
        ImmutableList<OpenAddress> Open,
        int Rounds
    ) : IProbed;

    private sealed record StartedPod(
        string Name,
        ImmutableList<OpenAddress> Open,
        int Rounds,
        Order Order,
        bool HeldBack
    ) : IProbed;

    private sealed class OutsideNamespace(
        KubernetesClusterFixture outsideFixture
    ) : KubernetesIntegrationTestBase(outsideFixture), IAsyncDisposable
    {
        public string Name => NamespaceName;

        ValueTask IAsyncDisposable.DisposeAsync() => new(base.DisposeAsync());
    }
}
