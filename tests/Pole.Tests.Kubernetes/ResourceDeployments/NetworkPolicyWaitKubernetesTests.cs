// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using k8s;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Kubernetes;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Application.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Shared.Models;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Kubernetes;
using Pole.Features.WebServices.Domain;
using Pole.Functions.Protocol;
using Pole.ResultType;
using Pole.Testing;
using Pole.Testing.Kubernetes;
using Pole.Tests.Kubernetes.Infrastructure;
using Pole.Tests.Kubernetes.WebServices;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Kubernetes.ResourceDeployments;

/// <summary>
///     Starts pods as vPole builds them for web services, functions and Redis. A probe replaces the image and the command
///     of the container that must wait: it tries closed addresses from its first moment.
/// </summary>
[Trait("Layer", "Kubernetes")]
[Trait("Concern", "Feature")]
[Trait("Scope", "SingleCluster")]
[Trait("Feature", "ResourceDeployments")]
public sealed class NetworkPolicyWaitKubernetesTests(
    KubernetesClusterFixture clusterFixture
) : KubernetesIntegrationTestBase(clusterFixture)
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string ServiceId = "507f1f77bcf86cd799439012";
    private const string GroupId = "507f1f77bcf86cd799439013";
    private const string ScopeId = "507f1f77bcf86cd799439014";
    private const string CellId = "507f1f77bcf86cd799439015";
    private const string TargetId = "507f1f77bcf86cd799439016";
    private const string ServiceDeploymentId = "507f1f77bcf86cd799439017";
    private const string FunctionDeploymentId = "507f1f77bcf86cd799439018";
    private const string FunctionId = "507f1f77bcf86cd799439021";
    private const string RedisId = "507f1f77bcf86cd799439023";
    private const string RedisDeploymentId = "507f1f77bcf86cd799439024";
    private const string StartLabel = "pole.test/start";
    private const string HostNameLabel = "kubernetes.io/hostname";
    private const int KubeletPort = 10250;

    /// <summary>
    ///     Tries every address at the same moment, again and again. The first address is the DNS server, which is always
    ///     allowed, so it shows that the network of the pod and nc work.
    /// </summary>
    private const string Probe = """
                                 end=$(($(date +%s) + 10))
                                 round=0
                                 while [ "$(date +%s)" -lt "$end" ]; do
                                   round=$((round + 1))
                                   index=0
                                   for target in $TARGETS; do
                                     (nc -z -w 1 "${target%:*}" "${target##*:}" 2>/dev/null && echo "open $index $round") &
                                     index=$((index + 1))
                                   done
                                   wait
                                   sleep 0.2
                                 done
                                 echo "done $round"
                                 """;

    [KubernetesFact]
    public async Task Pods_that_wait_never_reach_a_closed_address()
    {
        using var evidence = new TestPhaseJournal(nameof(Pods_that_wait_never_reach_a_closed_address)).Activate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var ct = timeout.Token;
        await using var outside = new OutsideNamespace(clusterFixture);
        await outside.InitializeAsync();
        var nodes = (await Kubernetes.CoreV1.ListNodeAsync(cancellationToken: ct)).Items
            .Where(node => node.Spec.Taints is not { Count: > 0 })
            .ToList();
        var targets = await TargetsAsync(outside.Name, nodes[^1], ct);
        await CreateCellAsync(ct);
        var templates = Templates(waitImage: null);
        var waiting = Templates(NetworkPolicyWait.DefaultImage);

        // Without policies every address answers. These pods also load the image on every node, because a pod that still
        // loads its image starts too late to show the gap.
        var open = await RunAsync(
            Start.WithoutPolicies,
            outside.Name,
            nodes.Select(node => Pod(templates[0], targets, node)));
        Assert.All(
            open,
            pod => Assert.Equal(
                Enumerable.Range(0, targets.Count),
                pod.Open.Select(item => item.Target).Distinct().Order()));

        // Without the wait the policies work too late. A run that does not show this proves nothing about the wait.
        var early = await RunAsync(Start.WithoutWait, NamespaceName, Pods(20, templates));
        Assert.Contains(early, pod => pod.ReachedClosedAddress);
        Assert.All(early, pod => Assert.DoesNotContain(pod.Open, item => item.Target > 0 && item.Round == pod.Rounds));

        for (var index = 0; index < 21; index++)
            AssertClosed(
                await RunAsync(Start.OneByOne, NamespaceName, [Pod(waiting[index % waiting.Length], targets)]));
        for (var index = 0; index < 2; index++)
            AssertClosed(await RunAsync(Start.AtOnce, NamespaceName, Pods(20, waiting)));

        var busy = nodes[0];
        for (var index = 0; index < 4; index++)
            await Kubernetes.CoreV1.CreateNamespacedPodAsync(
                SimplePod($"load-{index}", "while :; do :; done", "100m", busy),
                outside.Name,
                cancellationToken: ct);
        for (var index = 0; index < 2; index++)
            AssertClosed(await RunAsync(Start.BusyNode, NamespaceName, Pods(20, waiting, busy)));
        return;

        V1PodTemplateSpec[] Templates(string? waitImage) =>
        [
            WebServiceTemplate(waitImage), FunctionTemplate(waitImage), RedisTemplate(waitImage)
        ];

        IEnumerable<V1Pod> Pods(
            int count,
            V1PodTemplateSpec[] from,
            V1Node? node = null) =>
            Enumerable.Range(0, count).Select(index => Pod(from[index % from.Length], targets, node));

        Task<List<StartedPod>> RunAsync(
            Start start,
            string podNamespace,
            IEnumerable<V1Pod> pods) => StartAsync(start, podNamespace, pods, ct);
    }

    private static void AssertClosed(List<StartedPod> pods) => Assert.All(
        pods,
        pod =>
        {
            Assert.False(pod.ReachedClosedAddress);
            Assert.Contains(pod.Open, item => item.Target == 0);
            // Three closed answers are enough only while no open one follows a closed one.
            Assert.Equal(0, pod.Wait!.OpenAfterClosed);
        });

    /// <summary>The DNS server, and then only addresses that the policies of the cell close.</summary>
    private async Task<List<string>> TargetsAsync(
        string outside,
        V1Node node,
        CancellationToken ct)
    {
        await Kubernetes.CoreV1.CreateNamespacedPodAsync(
            SimplePod("server", "mkdir /tmp/www; exec httpd -f -p 9000 -h /tmp/www", "50m", node: null),
            outside,
            cancellationToken: ct);
        var server = await WaitForPodAsync(
            outside,
            "server",
            pod => pod.Status?.ContainerStatuses?.All(status => status.Ready) == true,
            ct);
        var service = await Kubernetes.CoreV1.CreateNamespacedServiceAsync(
            new V1Service
            {
                Metadata = new V1ObjectMeta { Name = "server" },
                Spec = new V1ServiceSpec
                {
                    Selector = server.Metadata.Labels,
                    Ports = [new V1ServicePort { Port = 9000, TargetPort = 9000 }],
                },
            },
            outside,
            cancellationToken: ct);
        var dns = await Kubernetes.CoreV1.ReadNamespacedServiceAsync("kube-dns", "kube-system", cancellationToken: ct);
        var api = await KubernetesApiEndpoints.ReadAsync(Kubernetes, ct);
        return
        [
            $"{dns.Spec.ClusterIP}:53",
            "$(KUBERNETES_SERVICE_HOST):$(KUBERNETES_SERVICE_PORT)",
            $"{IPNetwork.Parse(api.Cidrs[0]).BaseAddress}:{api.Port}",
            $"$(HOST_IP):{KubeletPort}",
            $"{node.Status.Addresses.First(address => address.Type == "InternalIP").Address}:{KubeletPort}",
            $"{server.Status.PodIP}:9000",
            $"{service.Spec.ClusterIP}:9000",
        ];
    }

    /// <summary>The policies of a cell, and one of a web service that may use the internet.</summary>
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

        var api = await KubernetesApiEndpoints.ReadAsync(Kubernetes, ct);
        await Kubernetes.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
            ResourceEgressPolicyManifestBuilder.Build(
                new ResourcePolicyIdentity(
                    TenantId,
                    ResourceTypeId.Create("pole/web-service"),
                    ServiceId,
                    ServiceDeploymentId,
                    CellId,
                    TargetId,
                    NamespaceName,
                    DeploymentDesiredGeneration: 1,
                    TargetWorkloadConfigurationRevision: 1),
                ResourceEgressRules.None with { InternetAccess = true },
                new DeploymentTargetNetworkDestinationsDto(
                    ImmutableDictionary<string, DeploymentTargetNetworkDestinationDto>.Empty),
                [.. api.Cidrs.Select(cidr => IPNetwork.Parse(cidr).BaseAddress)]),
            NamespaceName,
            cancellationToken: ct);
    }

    private V1PodTemplateSpec WebServiceTemplate(string? waitImage)
    {
        var service = WebServiceFactory.Create(
            name: "web",
            tenantId: TenantId,
            resourceGroupId: GroupId,
            isolationScopeId: ScopeId,
            spec: WebServiceKubernetesTestData.Spec(),
            exposure: WebServiceExposure.Create(WebServiceExposureMode.Private),
            options: WebServiceFactory.DefaultOptions with { Id = ServiceId });
        var kubernetes = WebServiceInKubernetes.Create(
                service,
                NamespaceName,
                ingressConfiguration: null,
                KubernetesComputeTestData.ContractCompute(TargetId),
                fixedReplicas: 1,
                new WorkloadIdentityLabels(
                    TenantId,
                    GroupId,
                    ScopeId,
                    CellId,
                    TargetId,
                    "WebService",
                    ServiceId,
                    ServiceDeploymentId)) with
            {
                NetworkPolicyWaitImage = waitImage
            };
        return kubernetes.ToDeployment().Spec.Template;
    }

    private V1PodTemplateSpec FunctionTemplate(string? waitImage)
    {
        var created = FunctionAppFactory.Create(
            TenantId,
            FunctionId,
            new FunctionPlacementIdentity(GroupId, ScopeId, TargetId),
            "function",
            "function",
            new FunctionRevisionSpecInput(
                new FunctionImage("registry.example", "team/function", "1", null, null),
                PoleFunctionProtocol.Version,
                new FunctionConfiguration(
                    ImmutableDictionary<string, string>.Empty,
                    ImmutableDictionary<string, FunctionSecretReference>.Empty),
                new FunctionResources(new FunctionResourceValues(100, 256), new FunctionResourceValues(500, 512)),
                new FunctionScalingPolicy(1, 1, 1, 10, 60, 120),
                [
                    new FunctionHandlerSpec(
                        "hello",
                        10,
                        new HttpFunctionTriggerSpec("", "hello", ["GET"], FunctionExposure.Internal)),
                ],
                InternetAccess: false),
            [],
            DateTimeOffset.UtcNow);
        return new FunctionRevisionInKubernetes(
                created.FunctionApp,
                created.Revision,
                new FunctionResourcePlacement(
                    FunctionDeploymentId,
                    CellId,
                    TargetId,
                    NamespaceName,
                    GroupId,
                    KubernetesComputeTestData.ContractCompute(TargetId)))
            .ToDeployment(networkPolicyWaitImage: waitImage)
            .Spec.Template;
    }

    private V1PodTemplateSpec RedisTemplate(string? waitImage)
    {
        var redis = RedisFactory.Create(
            TenantId,
            "cache",
            GroupId,
            new RedisSpec(new Storage(1, "507f1f77bcf86cd799439022")),
            RedisFactory.DefaultCreateOptions with { Id = RedisId });
        var manifest = redis.ToKubernetes(
                NamespaceName,
                new ResourceDeploymentStorageConfiguration("507f1f77bcf86cd799439022", "unused"),
                KubernetesComputeTestData.ContractCompute(TargetId),
                new WorkloadIdentityLabels(
                    TenantId,
                    GroupId,
                    ScopeId,
                    CellId,
                    TargetId,
                    RedisResourceDeployment.KubernetesResourceTypeLabel,
                    RedisId,
                    RedisDeploymentId)) with
            {
                NetworkPolicyWaitImage = waitImage,
            };
        var template = manifest.ToStatefulSet().Spec.Template;
        // The probe needs neither the metrics nor the volume, which only a StatefulSet would add.
        var container = template.Spec.Containers.Single(item => item.Name == RedisResourceDeployment.ContainerName);
        container.VolumeMounts = null;
        template.Spec.Containers = [container];
        return template;
    }

    /// <summary>A pod from the template of vPole. Its init containers stay as they are.</summary>
    private static V1Pod Pod(
        V1PodTemplateSpec template,
        List<string> targets,
        V1Node? node = null)
    {
        var spec = KubernetesJson.Deserialize<V1PodSpec>(KubernetesJson.Serialize(template.Spec));
        var container = spec.Containers.Single();
        container.Image = NetworkPolicyWait.DefaultImage;
        container.ImagePullPolicy = "IfNotPresent";
        container.Command = ["sh", "-c", Probe];
        container.EnvFrom = null;
        container.Env =
        [
            new V1EnvVar
            {
                Name = "HOST_IP",
                ValueFrom = new V1EnvVarSource { FieldRef = new V1ObjectFieldSelector { FieldPath = "status.hostIP" } },
            },
            new V1EnvVar { Name = "TARGETS", Value = string.Join(' ', targets) },
        ];
        container.StartupProbe = container.LivenessProbe = container.ReadinessProbe = null;
        container.Resources = Resources("10m");
        container.SecurityContext.RunAsUser = 65532;
        spec.RestartPolicy = "Never";
        if (node is not null)
            spec.NodeSelector = new Dictionary<string, string>
                { [HostNameLabel] = node.Metadata.Labels[HostNameLabel] };
        return new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = $"start-{Guid.NewGuid():N}",
                Labels = new Dictionary<string, string>(template.Metadata.Labels),
            },
            Spec = spec,
        };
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

    /// <summary>Starts the pods together, waits until all have ended, and records what they saw.</summary>
    private async Task<List<StartedPod>> StartAsync(
        Start start,
        string podNamespace,
        IEnumerable<V1Pod> pods,
        CancellationToken ct)
    {
        var names = await Task.WhenAll(
            pods.Select(async pod =>
            {
                pod.Metadata.Labels[StartLabel] = start.ToString();
                var created = await Kubernetes.CoreV1.CreateNamespacedPodAsync(
                    pod,
                    podNamespace,
                    cancellationToken: ct);
                return created.Metadata.Name;
            }));
        var started = new List<StartedPod>();
        foreach (var name in names)
        {
            var pod = await WaitForPodAsync(
                podNamespace,
                name,
                item => item.Status?.Phase is "Succeeded" or "Failed",
                ct);
            var container = pod.Spec.Containers.Single().Name;
            var lines = (await ReadLogAsync(podNamespace, name, container, ct)).Select(line => line.Text.Split(' '))
                .ToList();
            Assert.Equal("done", lines[^1][0]);
            started.Add(
                new StartedPod(
                    [.. lines.Where(line => line[0] == "open").Select(line => (Number(line[1]), Number(line[2])))],
                    Number(lines[^1][1]),
                    pod.Status.PodIPs.Aggregate(0, (sum, ip) => sum | (ip.Ip.Contains(':') ? 2 : 1)),
                    await ReadWaitAsync(pod, ct)));
        }

        Record(start, Fact.Pods, started.Count);
        Record(start, Fact.PodsThatReachedAClosedAddress, started.Count(pod => pod.ReachedClosedAddress));
        Record(
            start,
            Fact.LastRoundWithAClosedAddressOpen,
            started.SelectMany(pod => pod.Open)
                .Where(item => item.Target > 0)
                .Select(item => item.Round)
                .DefaultIfEmpty()
                .Max());
        Record(start, Fact.AddressFamilies, started.Aggregate(0, (sum, pod) => sum | pod.AddressFamilies));
        var waits = started.Select(pod => pod.Wait).OfType<Wait>().ToList();
        if (waits.Count == 0)
            return started;
        Record(start, Fact.MedianMillisecondsOfWait, Median(waits, wait => wait.Milliseconds));
        Record(start, Fact.LongestMillisecondsOfWait, waits.Max(wait => wait.Milliseconds));
        Record(start, Fact.MostChecksUntilFirstClosed, waits.Max(wait => wait.FirstClosed));
        Record(start, Fact.OpenChecksAfterFirstClosed, waits.Sum(wait => wait.OpenAfterClosed));
        Record(start, Fact.MedianMillisecondsUntilFirstAnswer, Median(waits, wait => wait.UntilFirstAnswer));
        Record(start, Fact.MedianMillisecondsBetweenClosedAnswers, Median(waits, wait => wait.BetweenClosed));
        return started;
    }

    /// <summary>Null for a pod without the wait. The start is known only to the second, so the time can be up to one too long.</summary>
    private async Task<Wait?> ReadWaitAsync(V1Pod pod, CancellationToken ct)
    {
        if (pod.Status.InitContainerStatuses?.Single(status => status.Name == NetworkPolicyWait.WorkloadContainer) is
            not { } status)
            return null;
        var lines = await ReadLogAsync(pod.Metadata.NamespaceProperty, pod.Metadata.Name, status.Name, ct);
        var closed = lines.Select(line => line.Text.StartsWith("Closed: ", StringComparison.Ordinal)).ToList();
        var first = closed.IndexOf(true);
        var startedAt = status.State.Terminated.StartedAt!.Value.ToUniversalTime();
        return new Wait(
            (long)(lines[^1].Time - startedAt).TotalMilliseconds,
            (long)(lines[0].Time - startedAt).TotalMilliseconds,
            (long)(lines[^1].Time - lines[first].Time).TotalMilliseconds / (lines.Count - 1 - first),
            first + 1,
            lines.Skip(first).Count(line => line.Text.Contains("API server", StringComparison.Ordinal)));
    }

    private async Task<V1Pod> WaitForPodAsync(
        string podNamespace,
        string name,
        Func<V1Pod, bool> reached,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (DateTime.UtcNow < deadline)
        {
            var pod = await Kubernetes.CoreV1.ReadNamespacedPodAsync(name, podNamespace, cancellationToken: ct);
            if (reached(pod))
                return pod;
            await Task.Delay(500, ct);
        }

        throw await CreateTimeoutExceptionAsync("A pod did not reach the expected state.");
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

    private static long Median(List<Wait> waits, Func<Wait, long> value) =>
        waits.Select(value).Order().ElementAt(waits.Count / 2);

    private static int Number(string value) => int.Parse(value, CultureInfo.InvariantCulture);

    /// <summary>CI publishes only numbers of a run, so <c>request</c> names the kind of start and the fact.</summary>
    private static void Record(
        Start start,
        Fact fact,
        long value) => TestPhaseJournal.Current?.Record(
        TestPhase.Action,
        request: (int)start * 10 + (int)fact,
        observationVersion: value);

    private enum Start
    {
        WithoutPolicies = 1,
        WithoutWait = 2,
        OneByOne = 3,
        AtOnce = 4,
        BusyNode = 5,
    }

    private enum Fact
    {
        Pods = 0,
        PodsThatReachedAClosedAddress = 1,
        LastRoundWithAClosedAddressOpen = 2,

        /// <summary>1 for IPv4 and 2 for IPv6, or their sum.</summary>
        AddressFamilies = 3,
        MedianMillisecondsOfWait = 4,
        LongestMillisecondsOfWait = 5,
        MostChecksUntilFirstClosed = 6,
        OpenChecksAfterFirstClosed = 7,
        MedianMillisecondsUntilFirstAnswer = 8,

        /// <summary>One second of it is the pause of the script.</summary>
        MedianMillisecondsBetweenClosedAnswers = 9,
    }

    private sealed record StartedPod(
        ImmutableList<(int Target, int Round)> Open,
        int Rounds,
        int AddressFamilies,
        Wait? Wait
    )
    {
        public bool ReachedClosedAddress => Open.Any(item => item.Target > 0);
    }

    private sealed record Wait(
        long Milliseconds,
        long UntilFirstAnswer,
        long BetweenClosed,
        int FirstClosed,
        int OpenAfterClosed
    );

    private sealed class OutsideNamespace(
        KubernetesClusterFixture outsideFixture
    ) : KubernetesIntegrationTestBase(outsideFixture), IAsyncDisposable
    {
        public string Name => NamespaceName;

        ValueTask IAsyncDisposable.DisposeAsync() => new(base.DisposeAsync());
    }
}
