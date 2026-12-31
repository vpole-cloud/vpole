// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using k8s;
using k8s.Models;
using MongoDB.Bson;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Runtime;
using Pole.Testing;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Kubernetes.Telemetry;

/// <summary>
///     Installs the collector chart and an exporter in front of a recording destination. One scenario, because the
///     installation takes most of the time and the claims depend on each other.
/// </summary>
[Trait("Layer", "Kubernetes")]
[Trait("Concern", "Feature")]
[Trait("Scope", "SingleCluster")]
[Trait("Feature", "Telemetry")]
public sealed partial class TelemetryCollectorKubernetesTests(
    KubernetesClusterFixture fixture
) : KubernetesIntegrationTestBase(fixture)
{
    private const string ScriptImage = "docker.io/library/python:3.14.11-alpine3.25";
    private const int MaximumObjectBytes = 1024 * 1024;
    private const int FillerDestinations = 500;
    private const int ResourcesPerFillerDestination = 10;
    private const int LongLines = 40;

    private const string DestinationA = "00000000000000000000000a";
    private const string DestinationB = "00000000000000000000000b";
    private const string DestinationC = "00000000000000000000000c";
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    private readonly string _id = Guid.NewGuid().ToString("N")[..8];

    [KubernetesFact("topology")]
    public async Task Collector_replaces_claimed_identity_and_loses_nothing_while_the_exporter_changes()
    {
        await using var resources = new TestResourceScope("telemetry-collector", TimeSpan.FromMinutes(6), Timings);
        await resources.RunAsync(() => RunAsync(resources));
    }

    private async Task RunAsync(TestResourceScope resources)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(25));
        var ct = timeout.Token;
        var nodes = (await Kubernetes.CoreV1.ListNodeAsync(cancellationToken: ct)).Items
            .Select(node => node.Metadata.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.True(nodes.Length > 1, "The source address has to survive the way from another node.");

        // Destinations: a accepts, b is refused for a while, c never answers and has a queue for a few records only.
        var a = Workload.Create(ObjectId.GenerateNewId().ToString());
        var aOverGrpc = Workload.Create(a.TenantId);
        var b = Workload.Create(ObjectId.GenerateNewId().ToString());
        var c = Workload.Create(b.TenantId);
        // Two more services of the group of a, whose default is the destination of a. The exporter does not know the first
        // one, as after its creation. The second one sends nothing by its own choice.
        var created = Workload.Create(a.TenantId) with { ResourceGroupId = a.ResourceGroupId };
        var silent = Workload.Create(a.TenantId) with { ResourceGroupId = a.ResourceGroupId };

        var namespaces = resources.CreateConcurrentCleanupGroup("delete telemetry namespaces", 4);
        var collector = await CreateNamespaceAsync(
            namespaces,
            fixture.Identity.CreateNamespaceName("telemetry"),
            new Dictionary<string, string>(),
            ct);
        var export = await CreateNamespaceAsync(
            namespaces,
            fixture.Identity.CreateNamespaceName("export"),
            Restricted,
            ct);
        var cellA = await CreateCellAsync(namespaces, a.TenantId, ct);
        var cellB = await CreateCellAsync(namespaces, b.TenantId, ct);

        await CreateScriptAsync(NamespaceName, "sink.py", ct);
        await CreatePodAsync(
            NamespaceName,
            Pod("sink", null, "sink.py", labels: new() { ["app"] = "sink" }, readyPort: 8080),
            ct);
        await CreateServiceAsync(NamespaceName, "sink", new() { ["app"] = "sink" }, 8080, [], null, ct);
        await WaitForPodsAsync(NamespaceName, "app=sink", 1, ct);
        var sink = $"http://sink.{NamespaceName}.svc:8080";
        await CommandAsync("mode/c/hang", ct);

        // The configuration is as large as the one of an installation with 5,000 resources and 500 destinations.
        TelemetryExporterDestination[] destinations =
        [
            Destination(DestinationA, $"{sink}/a", a.ResourceId, aOverGrpc.ResourceId) with
            {
                Groups = new TelemetryExporterGroups(
                    a.TenantId,
                    [a.ResourceGroupId],
                    [a.ResourceGroupId],
                    [a.ResourceGroupId],
                    [a.ResourceGroupId]),
            },
            Destination(DestinationB, $"{sink}/b", b.ResourceId),
            Destination(DestinationC, $"{sink}/c", c.ResourceId),
            .. Enumerable.Range(0, FillerDestinations)
                .Select(_ => Destination(
                    ObjectId.GenerateNewId().ToString(),
                    "http://telemetry.invalid",
                    [
                        .. Enumerable.Range(0, ResourcesPerFillerDestination)
                            .Select(_ => ObjectId.GenerateNewId().ToString()),
                    ])),
        ];
        var exporter = new TelemetryExporterSettings(
            TelemetryExporterSettings.DefaultImage,
            TelemetryExporterSettings.DefaultCleanupImage,
            export,
            Target.StorageClassName,
            StorageGib(destinations.Length));
        var exporterHost = $"{TelemetryExporterManifest.Name}.{export}.svc";
        var cluster = new TelemetryExporterCluster(Kubernetes, exporter);
        await cluster.EnsureNetworkPolicyAsync(
            TelemetryExporterNetworkPolicy.Build(
                exporter,
                collector,
                new DeploymentTargetNetworkDestinationsDto(
                    ImmutableDictionary<string, DeploymentTargetNetworkDestinationDto>.Empty.Add(
                        TelemetryExporterNetworkPolicy.AllowedDestinationPrefix + "sink",
                        new DeploymentTargetPodNetworkDestinationDto(
                            NamespaceName,
                            ImmutableDictionary<string, string>.Empty.Add("app", "sink"),
                            [8080])))),
            ct);
        var now = DateTimeOffset.UtcNow;
        var authority = await cluster.EnsureAuthorityAsync(now, ct);
        foreach (var (namespaceName, secret, names) in ((string, string, IReadOnlyCollection<string>)[])
                 [
                     (export, TelemetryExporterManifest.TlsSecretName, [exporterHost]),
                     (collector, TelemetryExporterReconciler.AgentTlsSecretName, []),
                     (collector, TelemetryExporterReconciler.ReceiverTlsSecretName, []),
                 ])
            Assert.True(await cluster.EnsureCertificateAsync(namespaceName, secret, authority, names, now, ct));

        await Kubernetes.CoreV1.CreateNamespacedServiceAsync(
            TelemetryExporterManifest.BuildService(exporter),
            export,
            cancellationToken: ct);
        var largest = await ApplyExporterAsync(exporter, 1, destinations, [silent.ResourceId], ct);
        Record(Fact.LargestConfigurationObject, largest);
        Assert.True(largest < MaximumObjectBytes);

        var release = $"tel-{_id}";
        resources.Defer(
            "uninstall the telemetry chart",
            token => HelmAsync(["uninstall", release, "--namespace", collector, "--ignore-not-found"], token));
        await HelmAsync(
            [
                "install", release, Path.Combine(RepositoryPaths.FindRoot(), "infrastructure", "telemetry-collector"),
                "--namespace", collector, "--wait", "--timeout", "5m",
                "--set", $"namespacePrefix={CellPrefix}", "--set", $"exporter.host={exporterHost}",
                "--set", "metrics.interval=5s", "--set", "metrics.timeout=4s", "--set", "kubelet.interval=10s",
                "--set", $"agent.statePath=/var/lib/{release}",
            ],
            ct);
        await WaitForExporterAsync(export, ct);
        Record(Fact.Installed, 1);
        var installation = await InspectAsync(collector, release, export, ct);
        Assert.Equal(TelemetryCollectorInspection.ChartVersion, installation.ChartVersion);
        Assert.Equal(new TelemetryCollectorPods(nodes.Length, nodes.Length), installation.Agent);
        // This test starts the exporter itself, so vPole has no state of it.
        Assert.Equal([TelemetryCollectorProblem.ExporterNotStarted], installation.Problems);

        await AllowMetricsAsync(cellA, a, collector, release, ct);
        await AllowMetricsAsync(cellB, b, collector, release, ct);

        var receiver = $"vpole-telemetry-receiver.{collector}.svc";
        await CreateScriptAsync(cellA, "workload.py", ct);
        await CreateScriptAsync(cellB, "workload.py", ct);
        await CreateScriptAsync(NamespaceName, "workload.py", ct);
        var claimedByB = Claims(a, Guid.NewGuid().ToString());
        var podB = await CreatePodAsync(
            cellB,
            Pod(
                "b",
                b,
                "workload.py",
                nodes[0],
                new Dictionary<string, string>(Environment("b", b, receiver, claimedByB, sink)) { ["LONG"] = "1" }),
            ct);
        await CreatePodAsync(
            cellB,
            Pod("c", c, "workload.py", nodes[^1], Environment("c", c, receiver, claimedByB, sink)),
            ct);
        // b is a worker: without port mappings, its Service has only the metrics port.
        await CreateServiceAsync(
            cellB,
            "worker",
            b.Labels,
            9090,
            b.Labels,
            new Dictionary<string, string> { ["vpole.cloud/metrics-path"] = "/custom" },
            ct);
        var claimedByA = Claims(b, podB.Metadata.Uid);
        await CreateServiceAsync(
            cellA,
            "web",
            a.Labels,
            8000,
            a.Labels,
            new Dictionary<string, string> { ["vpole.cloud/metrics-path"] = "/custom" },
            ct);
        var podsOfA = new List<V1Pod>();
        for (var index = 0; index < nodes.Length; index++)
        {
            var pod = Pod(
                $"a-{index}",
                a,
                "workload.py",
                nodes[index],
                Environment($"a-{index}", a, receiver, claimedByA, index == 0 ? sink : null));
            // A service sends the logs of all its containers, but not of the one that vPole adds.
            pod.Spec.InitContainers =
                [InitContainer(NetworkPolicyWait.WorkloadContainer, "by_vpole"), InitContainer("setup", "by_user")];
            podsOfA.Add(await CreatePodAsync(cellA, pod, ct));
        }

        var overGrpc = Pod(
            "a-grpc",
            aOverGrpc,
            "workload.py",
            nodes[^1],
            new Dictionary<string, string>(Environment("a-grpc", aOverGrpc, receiver, claimedByA, sink))
            {
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:4318",
            });
        overGrpc.Spec.Containers.Add(GrpcClient($"{receiver}:4317", aOverGrpc.DeploymentId));
        podsOfA.Add(await CreatePodAsync(cellA, overGrpc, ct));
        podsOfA.Add(
            await CreatePodAsync(
                cellA,
                Pod(
                    "a-once",
                    a,
                    "workload.py",
                    nodes[^1],
                    new Dictionary<string, string>(Environment("a-once", a, receiver, claimedByA, sink))
                        { ["ONCE"] = "1" }),
                ct));
        foreach (var (name, workload) in ((string, Workload)[])[("a-created", created), ("a-silent", silent)])
            podsOfA.Add(
                await CreatePodAsync(
                    cellA,
                    Pod(
                        name,
                        workload,
                        "workload.py",
                        nodes[^1],
                        Environment(name, workload, receiver, claimedByA, sink)),
                    ct));
        var silentPod = podsOfA[^1];
        podsOfA.Remove(silentPod);
        // It carries the labels of a resource, but no feature declares that this container has logs or metrics.
        var internalPart = await CreatePodAsync(
            cellA,
            Pod(
                "a-internal",
                a with { ResourceType = "SeaweedFS" },
                "workload.py",
                nodes[0],
                Environment("a-internal", a, receiver, claimedByA, sink)),
            ct);
        podsOfA.Add(internalPart);
        // It has more labels than the agent takes, beside a-0 on the same node.
        var overLimit = await CreatePodAsync(
            cellA,
            Pod(
                "a-over-limit",
                a,
                "workload.py",
                nodes[0],
                new Dictionary<string, string>(Environment("a-over-limit", a, receiver, claimedByA, sink))
                {
                    ["LABELS"] = "31",
                }),
            ct);
        podsOfA.Add(overLimit);
        // Neither has an identity: one has no labels, the other claims them outside a namespace of the tenant.
        await CreatePodAsync(
            NamespaceName,
            Pod("outsider", null, "workload.py", environment: Environment("outsider", a, receiver, claimedByA, null)),
            ct);
        await CreatePodAsync(
            NamespaceName,
            Pod("impostor", a, "workload.py", environment: Environment("impostor", a, receiver, claimedByA, null)),
            ct);

        // Pods of a whose header is missing or names another deployment, as after a reused address. Only OTLP is dropped.
        var withoutProof = new List<V1Pod>();
        foreach (var (name, headers) in ((string, string)[])
                 [
                     ("a-no-header", ""),
                     ("a-other-header", $"{WorkloadOtlpEnvironment.DeploymentHeader}={b.DeploymentId}"),
                 ])
            withoutProof.Add(
                await CreatePodAsync(
                    cellA,
                    Pod(
                        name,
                        a,
                        "workload.py",
                        nodes[0],
                        new Dictionary<string, string>(Environment(name, a, receiver, claimedByA, sink))
                        {
                            ["OTEL_EXPORTER_OTLP_HEADERS"] = headers,
                            ["ODD_TIMES"] = "1",
                        }),
                    ct));

        var uidsOfA = podsOfA.Concat(withoutProof).Select(pod => pod.Metadata.Uid).ToHashSet(StringComparer.Ordinal);
        string[] sentOverOtlp = ["logs/forged", "metrics/forged", "traces/forged"];
        string[] gathered =
        [
            "logs/stdout", "logs/by_user", "metrics/scraped", "metrics/container.cpu.time",
            "metrics/container.memory.working_set"
        ];
        await WaitForAsync(
            Fact.EverySignalArrived,
            state => podsOfA.All(pod => sentOverOtlp.All(kind => state.Count("a", pod.Metadata.Uid, kind) >= 20)) &&
                podsOfA.Take(nodes.Length).All(pod => state.Count("a", pod.Metadata.Uid, "metrics/scraped") > 0) &&
                gathered.All(kind => state.Count("a", podsOfA[0].Metadata.Uid, kind) > 0) &&
                sentOverOtlp.All(kind => state.Count("b", podB.Metadata.Uid, kind) >= 20) &&
                state.Count("b", podB.Metadata.Uid, "metrics/scraped") > 0 &&
                // The queue of b could not keep these beside the rest while it refuses.
                state.Finals.TryGetValue("large.b", out var large) &&
                state.Numbers.TryGetValue("b/large/b", out var ofLarge) && ofLarge.Unique == large &&
                state.Numbers.TryGetValue("b/long/b", out var ofLong) && ofLong.Unique == LongLines,
            ct);

        // c hangs with a full queue and b refuses, while a has to get its data at once.
        await CommandAsync("mode/b/refuse", ct);
        await CommandAsync("forget-delays", ct);
        await Task.Delay(TimeSpan.FromSeconds(30), ct);
        var isolated = await ReadStateAsync(ct);
        Record(Fact.SlowestMillisecondsBesideFailingDestinations, (long)(isolated.Slowest["a"] * 1000));
        Assert.InRange(isolated.Slowest["a"], 0, 10);

        // One destination less, so that the new pods also delete its queues. An application that sends all the time and repeats
        // nothing must not notice either rollout, also when the second one follows at once.
        await CommandAsync("once/run", ct);
        var onceStarted = Stopwatch.GetTimestamp();
        for (var revision = 2; revision <= 3; revision++)
        {
            await ApplyExporterAsync(exporter, revision, destinations[..^1], [silent.ResourceId], ct);
            await WaitForExporterAsync(export, ct);
            Record(Fact.ExporterReplaced, revision);
        }

        var onceSeconds = Stopwatch.GetElapsedTime(onceStarted).TotalSeconds;
        await CommandAsync("once/stop", ct);
        var once = (await WaitForAsync(
            Fact.RequestsSentOnceEnded,
            state => state.Finals.ContainsKey("failed.a-once"),
            ct)).Finals;
        Record(Fact.RequestsSentOnce, once["stream.a-once"]);
        Record(Fact.SlowestMillisecondsOfRequestSentOnce, once["slowest.a-once"]);
        Record(Fact.FailedRequestsSentOnce, once["failed.a-once"]);
        // Half of what it wants to send: a workload that stood still would notice nothing.
        Assert.True(once["stream.a-once"] > 5 * onceSeconds);
        Assert.True(once["failed.a-once"] == 0, await ReadFailedRequestsAsync(cellA, "a-once", ct));

        // The agent beside a and b is replaced while nothing takes its data.
        await ScaleExporterAsync(export, 0, ct);
        await WaitForPodsAsync(export, "", 0, ct);
        await Task.Delay(TimeSpan.FromSeconds(5), ct);
        await ReplaceAgentAsync(collector, nodes[0], ct);
        await ScaleExporterAsync(export, TelemetryExporterManifest.Replicas, ct);
        await WaitForExporterAsync(export, ct);
        Record(Fact.AgentReplacedWithoutExporter, 1);

        await CommandAsync("mode/b/accept", ct);
        await CommandAsync("stream/stop", ct);
        (Fact Fact, string Stream)[] streams =
        [
            (Fact.RecordsOverHttp, "a/stream/a-0"), (Fact.LogLinesBesideHttp, "a/stdout/a-0"),
            (Fact.RecordsSentOnce, "a/stream/a-once"), (Fact.RecordsOverGrpc, "a/stream/a-grpc"),
            (Fact.LogLinesBesideGrpc, "a/stdout/a-grpc"),
            (Fact.RecordsOfCreatedService, "a/stream/a-created"), (Fact.LogLinesOfCreatedService, "a/stdout/a-created"),
            (Fact.RecordsToRefusingDestination, "b/stream/b"), (Fact.LogLinesToRefusingDestination, "b/stdout/b"),
            (Fact.LongLogLines, "b/long/b"), (Fact.RecordsOfLargeRequest, "b/large/b"),
        ];
        var final = await WaitForAsync(
            Fact.EveryRecordArrived,
            state => streams.All(item => state.Finals.TryGetValue(item.Stream[2..].Replace('/', '.'), out var sent) &&
                state.Numbers.TryGetValue(item.Stream, out var numbers) && numbers.Unique == sent &&
                numbers.Last == sent - 1) && state.Finals.ContainsKey("scrapes.a-over-limit") && withoutProof
                .Append(silentPod)
                .All(pod => state.Finals.ContainsKey($"stream.{pod.Metadata.Name}")),
            ct);
        Record(Fact.RecordsWithoutProof, withoutProof.Sum(pod => final.Finals[$"stream.{pod.Metadata.Name}"]));
        // The service that sends nothing has sent as much as the others, and the default of its group got none of it.
        Record(Fact.RecordsOfSilentService, final.Finals["stream.a-silent"]);
        Assert.True(final.Finals["stream.a-silent"] > 0);
        Assert.DoesNotContain(final.Groups, group => group.Identity["k8s.pod.uid"] == silentPod.Metadata.Uid);
        // The receiver took all of them, and the log lines of the same pods arrived.
        Assert.All(withoutProof, pod => Assert.True(final.Finals[$"stream.{pod.Metadata.Name}"] > 0));
        Assert.All(withoutProof, pod => Assert.True(final.Count("a", pod.Metadata.Uid, "logs/stdout") > 0));
        Assert.All(
            withoutProof,
            pod => Assert.All(
                [.. sentOverOtlp, "logs/stream"],
                kind => Assert.Equal(0, final.Count("a", pod.Metadata.Uid, kind))));
        // The agent has asked for the metrics, but took none of them. All others go on.
        Record(Fact.ScrapesOverLimit, final.Finals["scrapes.a-over-limit"]);
        Assert.True(final.Finals["scrapes.a-over-limit"] > 0);
        Assert.Equal(0, final.Count("a", overLimit.Metadata.Uid, "metrics/scraped"));
        Assert.True(final.Count("a", overLimit.Metadata.Uid, "logs/stdout") > 0);
        await WaitForDroppedAsync(
            collector,
            new TelemetrySender(a.TenantId, a.ResourceId),
            final.Finals["stream.a-no-header"],
            final.Finals["stream.a-other-header"],
            ct);
        // c is left out: nothing that it sent can arrive.
        Record(Fact.RecordsSent, streams.Sum(item => final.Numbers[item.Stream].Unique));
        foreach (var (fact, stream) in streams)
            Record(fact, final.Numbers[stream].Unique);
        Record(Fact.PodsWithAnEarlyRecord, final.Earliest.Count);
        Record(
            Fact.RecordsRepeated,
            streams.Sum(item => final.Numbers[item.Stream].Total - final.Numbers[item.Stream].Unique));
        Record(Fact.EarliestMillisecondsAfterStart, final.Earliest.Values.Min());
        Record(Fact.LatestFirstMillisecondsAfterStart, final.Earliest.Values.Max());

        Assert.DoesNotContain(final.Groups, group => group.Name == "by_vpole");
        Assert.All(final.Groups, group => Assert.Empty(group.Claimed));
        Assert.All(final.Groups, group => Assert.DoesNotContain("target_info", group.Name, StringComparison.Ordinal));
        Assert.All(final.Groups, group => Assert.Null(group.Identity["vpole.namespace.tenant.id"]));
        Assert.All(final.Groups, group => Assert.Null(group.Identity["vpole.resource.type"]));
        Assert.True(final.Count("a", internalPart.Metadata.Uid, "logs/stream") > 0);
        Assert.Equal(0, final.Count("a", internalPart.Metadata.Uid, "logs/stdout"));
        Assert.Equal(0, final.Count("a", internalPart.Metadata.Uid, "metrics/scraped"));
        Assert.All(final.Groups, group => Assert.Contains(group.Destination, new[] { "a", "b" }));
        Assert.All(
            final.Groups.Where(group => group.Destination == "a"),
            group =>
            {
                Assert.Equal(a.TenantId, group.Identity["vpole.tenant.id"]);
                Assert.Equal(cellA, group.Identity["k8s.namespace.name"]);
                Assert.Contains(group.Identity["k8s.pod.uid"]!, uidsOfA);
            });
        Assert.All(
            final.Groups.Where(group => group.Destination == "b"),
            group =>
            {
                Assert.Equal(b.TenantId, group.Identity["vpole.tenant.id"]);
                Assert.Equal(b.ResourceId, group.Identity["vpole.resource.id"]);
                Assert.Equal(podB.Metadata.Uid, group.Identity["k8s.pod.uid"]);
            });

        await AssertOpenedFilesAsync(collector, ct);
        await AssertNothingRestartedAsync(collector, ct);
        await AssertNothingRestartedAsync(export, ct);
    }

    private string CellPrefix => $"tel{_id}";

    private static Dictionary<string, string> Restricted =>
        new()
        {
            ["pod-security.kubernetes.io/enforce"] = "restricted",
        };

    /// <summary>The name comes from the generator of vPole, so a change of its format breaks this test and not the logs.</summary>
    private async Task<string> CreateCellAsync(
        TestResourceCleanupGroup cleanup,
        string tenantId,
        CancellationToken ct)
    {
        var scopeId = ObjectId.GenerateNewId().ToString();
        var name = new RuntimeCellNamespaceNameGenerator(new KubernetesOptions { NamespaceNamePrefix = CellPrefix })
            .Invoke(tenantId, scopeId);
        var cell = RuntimeCellFactory.Create(
            tenantId,
            ObjectId.GenerateNewId().ToString(),
            scopeId,
            ObjectId.GenerateNewId().ToString(),
            name,
            RuntimeCellFactory.DefaultOptions);
        await CreateNamespaceAsync(cleanup, name, RuntimeCellNamespaceManifestBuilder.Build(cell).Metadata.Labels, ct);
        // Only ingress: vPole does not open the way from a workload to the receiver yet.
        await Kubernetes.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
            RuntimeCellNetworkPolicyManifestBuilder.Build(cell)
                .Single(policy => policy.Metadata.Name == RuntimeCellNetworkPolicyManifestBuilder.Name),
            name,
            cancellationToken: ct);
        return name;
    }

    /// <summary>The policy that vPole writes for a deployment when the target names the agent as its collector.</summary>
    private Task AllowMetricsAsync(
        string cell,
        Workload workload,
        string collectorNamespace,
        string release,
        CancellationToken ct)
    {
        var type = ResourceTypeId.Create("pole/web-service");
        var request = new ResourceIngressPolicyRequest(
            workload.TenantId,
            type,
            workload.ResourceId,
            workload.DeploymentId,
            workload.CellId,
            ObjectId.GenerateNewId().ToString(),
            cell,
            ResourceMetricsPolicy.Purpose,
            1,
            1,
            [NetworkPort.Create(9090)]);
        var agent = new ResourceIngressPolicyPodSource(
            collectorNamespace,
            ImmutableDictionary<string, string>.Empty
                .Add("app.kubernetes.io/instance", release)
                .Add("app.kubernetes.io/component", "agent"));
        return Kubernetes.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
            ResourceIngressPolicyManifestBuilder.Build(request, agent, ResourceMetricsPolicy.Definition(type)),
            cell,
            cancellationToken: ct);
    }

    private async Task<string> CreateNamespaceAsync(
        TestResourceCleanupGroup cleanup,
        string name,
        IDictionary<string, string> labels,
        CancellationToken ct)
    {
        await cleanup.CreateAsync(
            $"delete namespace '{name}'",
            token =>
            {
                var all = new Dictionary<string, string>(labels, StringComparer.Ordinal);
                foreach (var (key, value) in fixture.Identity.NamespaceLabels)
                    all[key] = value;
                return Kubernetes.CoreV1.CreateNamespaceAsync(
                    new V1Namespace { Metadata = new V1ObjectMeta { Name = name, Labels = all } },
                    cancellationToken: token);
            },
            (created, token) => OwnedTestNamespace.DeleteAsync(
                Kubernetes,
                name,
                created.Metadata.Uid,
                fixture.Identity,
                $"on target '{Target.Key}'",
                TimeSpan.FromMinutes(4),
                Timings,
                token),
            ct);
        return name;
    }

    private Task CreateSecretAsync(
        string namespaceName,
        V1Secret secret,
        CancellationToken ct) =>
        Kubernetes.CoreV1.CreateNamespacedSecretAsync(secret, namespaceName, cancellationToken: ct);

    private async Task CreateScriptAsync(
        string namespaceName,
        string file,
        CancellationToken ct) => await Kubernetes.CoreV1.CreateNamespacedConfigMapAsync(
        new V1ConfigMap
        {
            Metadata = new V1ObjectMeta { Name = Path.GetFileNameWithoutExtension(file) },
            Data = new Dictionary<string, string>
            {
                [file] = await File.ReadAllTextAsync(
                    Path.Combine(RepositoryPaths.FindRoot(), "tests", "Pole.Tests.Kubernetes", "Telemetry", file),
                    ct),
            },
        },
        namespaceName,
        cancellationToken: ct);

    private Task CreateServiceAsync(
        string namespaceName,
        string name,
        Dictionary<string, string> selector,
        int port,
        Dictionary<string, string> labels,
        Dictionary<string, string>? annotations,
        CancellationToken ct) => Kubernetes.CoreV1.CreateNamespacedServiceAsync(
        new V1Service
        {
            Metadata = new V1ObjectMeta { Name = name, Labels = labels, Annotations = annotations },
            Spec = new V1ServiceSpec
            {
                Selector = selector,
                Ports = [new V1ServicePort { Name = $"p0-{port}", Port = port, TargetPort = port }],
            },
        },
        namespaceName,
        cancellationToken: ct);

    private Task<V1Pod> CreatePodAsync(
        string namespaceName,
        V1Pod pod,
        CancellationToken ct) => Kubernetes.CoreV1.CreateNamespacedPodAsync(pod, namespaceName, cancellationToken: ct);

    /// <param name="readyPort">
    ///     The last port that the script opens. The pod is ready only when it listens there, so a test can wait for the pod
    ///     and then call it once. A script that nobody calls right after its start needs none.
    /// </param>
    private static V1Pod Pod(
        string name,
        Workload? workload,
        string script,
        string? node = null,
        Dictionary<string, string>? environment = null,
        Dictionary<string, string>? labels = null,
        int? readyPort = null) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, Labels = labels ?? workload?.Labels },
        Spec = new V1PodSpec
        {
            NodeName = node,
            AutomountServiceAccountToken = false,
            EnableServiceLinks = false,
            TerminationGracePeriodSeconds = 1,
            SecurityContext = RestrictedPodSecurity.Pod(65532, 65532),
            Containers =
            [
                new V1Container
                {
                    Name = "web",
                    Image = ScriptImage,
                    Command = ["python", "-I", $"/scripts/{script}"],
                    Env = environment?.Select(pair => new V1EnvVar { Name = pair.Key, Value = pair.Value }).ToList(),
                    Ports =
                    [
                        new V1ContainerPort { Name = "p0-8000", ContainerPort = 8000 },
                        new V1ContainerPort { Name = "metrics", ContainerPort = 9090 },
                    ],
                    // The probe is for the start. Later a busy script must not leave its Service because of one slow answer.
                    ReadinessProbe = readyPort is { } port
                        ? new V1Probe
                        {
                            TcpSocket = new V1TCPSocketAction { Port = port },
                            PeriodSeconds = 1,
                            FailureThreshold = 60,
                        }
                        : null,
                    SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: true),
                    Resources = Resources("10m", "48Mi", "256Mi"),
                    VolumeMounts =
                        [new V1VolumeMount { Name = "scripts", MountPath = "/scripts", ReadOnlyProperty = true }],
                },
            ],
            Volumes =
            [
                new V1Volume
                {
                    Name = "scripts",
                    ConfigMap = new V1ConfigMapVolumeSource { Name = Path.GetFileNameWithoutExtension(script) },
                },
            ],
        },
    };

    /// <summary>Writes one line and ends.</summary>
    private static V1Container InitContainer(string name, string line) => new()
    {
        Name = name,
        Image = ScriptImage,
        Command = ["echo", line],
        SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: true),
        Resources = Resources("10m", "16Mi", "64Mi"),
    };

    /// <summary>Takes OTLP over HTTP on the loopback address and sends it over gRPC, as most SDKs do.</summary>
    private static V1Container GrpcClient(string receiver, string deploymentId) => new()
    {
        Name = "otlp-grpc-client",
        Image = TelemetryExporterSettings.DefaultImage,
        Args =
        [
            "--config=yaml:receivers::otlp::protocols::http::endpoint: 127.0.0.1:4318",
            $"--config=yaml:exporters::otlp_grpc::endpoint: {receiver}",
            $"--config=yaml:exporters::otlp_grpc::headers::{WorkloadOtlpEnvironment.DeploymentHeader}: '{deploymentId}'",
            "--config=yaml:exporters::otlp_grpc::tls::insecure: true",
            "--config=yaml:service::telemetry::metrics::level: none",
            .. new[] { "logs", "metrics", "traces" }.SelectMany(signal => new[]
            {
                $"--config=yaml:service::pipelines::{signal}::receivers: [otlp]",
                $"--config=yaml:service::pipelines::{signal}::exporters: [otlp_grpc]",
            }),
        ],
        SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: true),
        Resources = Resources("10m", "64Mi", "256Mi"),
    };

    private static V1ResourceRequirements Resources(
        string cpu,
        string memory,
        string memoryLimit) => new()
    {
        Requests = new Dictionary<string, ResourceQuantity> { ["cpu"] = new(cpu), ["memory"] = new(memory) },
        Limits = new Dictionary<string, ResourceQuantity> { ["memory"] = new(memoryLimit) },
    };

    private static Dictionary<string, string> Environment(
        string name,
        Workload workload,
        string receiver,
        string claims,
        string? sink)
    {
        var environment = new Dictionary<string, string> { ["NAME"] = name, ["FORGED"] = claims };
        foreach (var variable in new WorkloadOtlpEnvironment(receiver, workload.DeploymentId).AddTo(
                     [],
                     new Dictionary<string, string>()))
            environment[variable.Name] = variable.Value;
        if (sink is not null)
            environment["SINK"] = sink;
        return environment;
    }

    /// <summary>A complete and consistent identity of somebody else, with the attribute that the collector uses itself.</summary>
    private static string Claims(Workload victim, string podUid) => string.Join(
        ',',
        $"vpole.tenant.id={victim.TenantId}",
        $"vpole.resource_group.id={victim.ResourceGroupId}",
        $"vpole.namespace.tenant.id={victim.TenantId}",
        $"vpole.resource.id={victim.ResourceId}",
        $"vpole.resource_deployment.id={victim.DeploymentId}",
        $"k8s.pod.uid={podUid}",
        "k8s.pod.name=forged",
        "k8s.namespace.name=forged");

    private static TelemetryExporterDestination Destination(
        string id,
        string endpoint,
        params ImmutableArray<string> resources) => new(
        id,
        new ExternalTelemetryConnection(
            endpoint,
            TelemetryDestinationProtocol.HttpProtobuf,
            TelemetryDestinationTlsMode.Insecure,
            []),
        new TelemetryDestinationCredentials(1, ImmutableDictionary<string, string>.Empty, null),
        new TelemetryExporterResources(resources, resources, resources));

    /// <summary>The smallest volume with room for all queues. The local volumes of the lab do not reserve the space.</summary>
    private static int StorageGib(int destinations) => Enumerable.Range(1, 1_000)
        .First(gib => TelemetryExporterConfiguration.MaximumQueues((long)gib << 30) >= destinations * 3);

    private async Task<int> ApplyExporterAsync(
        TelemetryExporterSettings settings,
        int revision,
        IReadOnlyList<TelemetryExporterDestination> destinations,
        IReadOnlyList<string> ownChoices,
        CancellationToken ct)
    {
        var namespaceName = settings.Namespace;
        var configuration = ReadableForSink(
            TelemetryExporterConfiguration.Create(
                destinations,
                ownChoices,
                (long)settings.StorageGib << 30,
                TelemetryExporterHistory.None));
        Assert.Empty(configuration.Rejected);
        foreach (var secret in TelemetryExporterManifest.BuildConfiguration(settings, revision, configuration))
            await CreateSecretAsync(namespaceName, secret, ct);
        var desired = TelemetryExporterManifest.BuildStatefulSet(settings, revision, configuration);
        if (revision == 1)
        {
            await Kubernetes.AppsV1.CreateNamespacedStatefulSetAsync(desired, namespaceName, cancellationToken: ct);
        }
        else
        {
            var current = await Kubernetes.AppsV1.ReadNamespacedStatefulSetAsync(
                desired.Metadata.Name,
                namespaceName,
                cancellationToken: ct);
            current.Spec.Template = desired.Spec.Template;
            await Kubernetes.AppsV1.ReplaceNamespacedStatefulSetAsync(
                current,
                desired.Metadata.Name,
                namespaceName,
                cancellationToken: ct);
        }

        return configuration.Files.Values.Max(file => file.Length);
    }

    /// <summary>
    ///     The sink reads only plain JSON, and the queue of c has to be full soon. Everything else stays as vPole writes it.
    /// </summary>
    private static TelemetryExporterConfiguration ReadableForSink(TelemetryExporterConfiguration configuration)
    {
        var files = configuration.Files.ToDictionary(StringComparer.Ordinal);
        foreach (var (name, content) in configuration.Files)
        {
            if (!name.StartsWith("destinations-", StringComparison.Ordinal))
                continue;
            var file = JsonNode.Parse(content)!;
            foreach (var (exporter, settings) in file["exporters"]!.AsObject())
            {
                settings!["encoding"] = "json";
                settings["compression"] = "none";
                settings["retry_on_failure"]!["max_interval"] = "5s";
                if (exporter == $"otlp_http/{DestinationC}")
                {
                    var queue = settings["sending_queue"]!;
                    queue["queue_size"] = 20_000;
                    queue["batch"]!["min_size"] = 0;
                    queue["batch"]!["max_size"] = 20_000;
                }
            }

            files[name] = file.ToJsonString();
        }

        return configuration with { Files = files };
    }

    private async Task ScaleExporterAsync(
        string namespaceName,
        int replicas,
        CancellationToken ct)
    {
        var exporter = await Kubernetes.AppsV1.ReadNamespacedStatefulSetAsync(
            TelemetryExporterManifest.Name,
            namespaceName,
            cancellationToken: ct);
        exporter.Spec.Replicas = replicas;
        await Kubernetes.AppsV1.ReplaceNamespacedStatefulSetAsync(
            exporter,
            TelemetryExporterManifest.Name,
            namespaceName,
            cancellationToken: ct);
    }

    private async Task ReplaceAgentAsync(
        string namespaceName,
        string node,
        CancellationToken ct)
    {
        const string agents = "app.kubernetes.io/component=agent";
        var pods = await Kubernetes.CoreV1.ListNamespacedPodAsync(
            namespaceName,
            labelSelector: agents,
            cancellationToken: ct);
        var agent = Assert.Single(pods.Items, pod => pod.Spec.NodeName == node);
        await Kubernetes.CoreV1.DeleteNamespacedPodAsync(agent.Metadata.Name, namespaceName, cancellationToken: ct);
        var until = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < until)
        {
            pods = await Kubernetes.CoreV1.ListNamespacedPodAsync(
                namespaceName,
                labelSelector: agents,
                cancellationToken: ct);
            if (pods.Items.Any(pod => pod.Spec.NodeName == node && pod.Metadata.Uid != agent.Metadata.Uid &&
                    pod.Status?.ContainerStatuses?.All(status => status.Ready) == true))
                return;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        throw await CreateTimeoutExceptionAsync("The telemetry agent was not replaced.");
    }

    private async Task WaitForExporterAsync(string namespaceName, CancellationToken ct)
    {
        var until = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < until)
        {
            var current = await Kubernetes.AppsV1.ReadNamespacedStatefulSetAsync(
                TelemetryExporterManifest.Name,
                namespaceName,
                cancellationToken: ct);
            if (current.Status is { } status && status.ObservedGeneration >= current.Metadata.Generation &&
                status.UpdateRevision == status.CurrentRevision &&
                status.AvailableReplicas == TelemetryExporterManifest.Replicas)
                return;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        throw await CreateTimeoutExceptionAsync("The telemetry exporter was not ready.");
    }

    private async Task WaitForPodsAsync(
        string namespaceName,
        string selector,
        int count,
        CancellationToken ct)
    {
        var until = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < until)
        {
            var pods = await Kubernetes.CoreV1.ListNamespacedPodAsync(
                namespaceName,
                labelSelector: selector,
                cancellationToken: ct);
            if (pods.Items.Count(pod => pod.Status?.ContainerStatuses?.All(status => status.Ready) == true) == count)
                return;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        throw await CreateTimeoutExceptionAsync($"Pods '{selector}' were not ready.");
    }

    private async Task<SinkState> WaitForAsync(
        Fact fact,
        Func<SinkState, bool> reached,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        SinkState? state = null;
        while (Stopwatch.GetElapsedTime(started) < Patience)
        {
            state = await ReadStateAsync(ct);
            if (reached(state))
            {
                Record(fact, (long)Stopwatch.GetElapsedTime(started).TotalSeconds);
                return state;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        throw await CreateTimeoutExceptionAsync(
            $"Telemetry did not reach '{fact}': {JsonSerializer.Serialize(state, SinkState.Json)}");
    }

    /// <summary>The first errors that an application got. They can contain addresses of the test cluster only.</summary>
    private async Task<string> ReadFailedRequestsAsync(
        string namespaceName,
        string pod,
        CancellationToken ct)
    {
        await using var log = await Kubernetes.CoreV1.ReadNamespacedPodLogAsync(
            pod,
            namespaceName,
            cancellationToken: ct);
        using var reader = new StreamReader(log);
        return string.Join(
            '\n',
            (await reader.ReadToEndAsync(ct)).Split('\n')
            .Where(line => line.StartsWith("once-failed-", StringComparison.Ordinal))
            .Take(5));
    }

    private Task CommandAsync(string path, CancellationToken ct) => ReadSinkAsync(path, ct);

    private async Task<SinkState> ReadStateAsync(CancellationToken ct) =>
        JsonSerializer.Deserialize<SinkState>(await ReadSinkAsync("state", ct), SinkState.Json)!;

    private Task<string> ReadSinkAsync(string path, CancellationToken ct) =>
        ReadPodAsync(NamespaceName, "sink:8080", path, ct);

    private async Task<string> ReadPodAsync(
        string namespaceName,
        string pod,
        string path,
        CancellationToken ct)
    {
        await using var stream = await Kubernetes.CoreV1.ConnectGetNamespacedPodProxyWithPathAsync(
            pod,
            namespaceName,
            path,
            cancellationToken: ct);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(ct);
    }

    /// <summary>The receivers name who forgot the header, and vPole reads it from their logs.</summary>
    private async Task WaitForDroppedAsync(
        string namespaceName,
        TelemetrySender sender,
        long withoutHeader,
        long withOtherHeader,
        CancellationToken ct)
    {
        await WaitUntilAsync(
            "The receivers did not report the data that they dropped.",
            async () =>
            {
                var pods = await Kubernetes.CoreV1.ListNamespacedPodAsync(
                    namespaceName,
                    labelSelector: "app.kubernetes.io/component=receiver",
                    cancellationToken: ct);
                var dropped = new List<DroppedTelemetry>();
                foreach (var pod in pods.Items)
                {
                    await using var log = await Kubernetes.CoreV1.ReadNamespacedPodLogAsync(
                        pod.Metadata.Name,
                        namespaceName,
                        timestamps: true,
                        cancellationToken: ct);
                    using var reader = new StreamReader(log);
                    dropped.AddRange(
                        (await reader.ReadToEndAsync(ct)).Split('\n')
                        .Select(TelemetryLogLine.Parse)
                        .OfType<TelemetryLogLine>()
                        .Select(TelemetryDropLog.Read)
                        .OfType<DroppedTelemetry>());
                }

                Assert.All(dropped, drop => Assert.True(drop.Sender is null || drop.Sender == sender));
                var logs = dropped.Where(drop => drop.Signal == TelemetrySignalKind.Logs)
                    .ToLookup(drop => drop.Sender is null, drop => drop.Count);
                Record(Fact.DroppedRecordsInLog, logs.Sum(counts => counts.Sum()));
                return logs[false].Sum() >= withoutHeader && logs[true].Sum() >= withOtherHeader;
            },
            ct);
    }

    /// <summary>The agent runs as root, so it must not even open the log of a pod outside the runtime cells.</summary>
    private async Task AssertOpenedFilesAsync(string namespaceName, CancellationToken ct)
    {
        var agents = await Kubernetes.CoreV1.ListNamespacedPodAsync(
            namespaceName,
            labelSelector: "app.kubernetes.io/component=agent",
            cancellationToken: ct);
        var opened = new List<string>();
        foreach (var agent in agents.Items)
        {
            await using var log = await Kubernetes.CoreV1.ReadNamespacedPodLogAsync(
                agent.Metadata.Name,
                namespaceName,
                cancellationToken: ct);
            using var reader = new StreamReader(log);
            opened.AddRange(
                OpenedFile().Matches(await reader.ReadToEndAsync(ct)).Select(match => match.Groups[1].Value));
        }

        Record(Fact.OpenedLogFiles, opened.Count);
        Assert.NotEmpty(opened);
        Assert.All(opened, path => Assert.StartsWith($"/var/log/pods/{CellPrefix}-t-", path, StringComparison.Ordinal));
        Assert.All(
            opened,
            path => Assert.DoesNotContain($"/{NetworkPolicyWait.WorkloadContainer}/", path, StringComparison.Ordinal));
    }

    private async Task AssertNothingRestartedAsync(string namespaceName, CancellationToken ct)
    {
        var pods = await Kubernetes.CoreV1.ListNamespacedPodAsync(namespaceName, cancellationToken: ct);
        Assert.All(
            pods.Items.SelectMany(pod => pod.Status.ContainerStatuses),
            status => Assert.Equal(0, status.RestartCount));
    }

    private async Task HelmAsync(IEnumerable<string> arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo(
            fixture.State.HelmPath ?? throw new InvalidOperationException("The selected lab does not expose helm."))
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add("--kubeconfig");
        start.ArgumentList.Add(Target.KubeconfigPath);
        start.ArgumentList.Add("--kube-context");
        start.ArgumentList.Add(Target.Context);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Helm did not start.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        await output;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Helm failed: {SanitizeDiagnostic(await error)}");
    }

    /// <summary>CI publishes only numbers of a run, so each fact has a fixed one: <c>request</c> names it.</summary>
    private static void Record(Fact fact, long value) => TestPhaseJournal.Current?.Record(
        TestPhase.Action,
        request: (long)fact,
        observationVersion: value);

    [GeneratedRegex("Started watching file.*?\"path\": \"([^\"]+)\"")]
    private static partial Regex OpenedFile();

    private enum Fact
    {
        LargestConfigurationObject = 1,
        Installed = 2,
        EverySignalArrived = 3,
        SlowestMillisecondsBesideFailingDestinations = 4,
        ExporterReplaced = 5,
        EveryRecordArrived = 6,
        RecordsSent = 7,
        RecordsRepeated = 8,
        EarliestMillisecondsAfterStart = 9,
        LatestFirstMillisecondsAfterStart = 10,
        OpenedLogFiles = 11,
        PodsWithAnEarlyRecord = 12,
        RecordsOverHttp = 13,
        LogLinesBesideHttp = 14,
        RecordsOverGrpc = 15,
        LogLinesBesideGrpc = 16,
        RecordsToRefusingDestination = 17,
        LogLinesToRefusingDestination = 18,
        LongLogLines = 19,
        AgentReplacedWithoutExporter = 20,
        RecordsOfLargeRequest = 21,
        ExporterStartedByReconciler = 22,
        RequestsToAllowedAddress = 23,
        RequestsToClosedAddresses = 24,
        ClosedAddressesReachedByOthers = 25,
        SecondsUntilRevokedValueWasGone = 26,
        FailedConnectionsToClosedAddresses = 27,

        /// <summary>A sum of <see cref="ConnectionErrors" />.</summary>
        ErrorsOfClosedAddresses = 28,
        WaitsForNetworkPolicy = 29,
        LongestSecondsUntilNetworkPolicy = 30,
        MostChecksUntilFirstClosed = 31,
        OpenChecksAfterFirstClosed = 32,

        /// <summary>The <see cref="ClosedError.Code" /> of an error that the test does not accept.</summary>
        UnexpectedErrorOfClosedAddress = 33,
        RecordsWithoutProof = 34,
        RequestsAfterLostNode = 35,

        /// <summary>Destinations whose delivery state vPole has read from the exporter.</summary>
        DeliveryStates = 36,

        /// <summary>What the receivers say about <see cref="RecordsWithoutProof" />, with the other data of these pods.</summary>
        DroppedRecordsInLog = 37,

        /// <summary>Answers of a pod with more labels than the agent takes.</summary>
        ScrapesOverLimit = 38,

        /// <summary>Destinations that deliver after a corrected credential and a moved service.</summary>
        DeliveryStatesAfterChange = 39,
        ConflictsOfFullTurn = 40,

        /// <summary>Seconds until the application that repeats nothing had an answer to every request.</summary>
        RequestsSentOnceEnded = 41,
        RequestsSentOnce = 42,
        SlowestMillisecondsOfRequestSentOnce = 43,
        FailedRequestsSentOnce = 44,
        RecordsSentOnce = 45,

        /// <summary>From a service that the exporter knows only by its group.</summary>
        RecordsOfCreatedService = 46,
        LogLinesOfCreatedService = 47,
        RecordsOfSilentService = 48,
    }

    [Flags]
    private enum ConnectionErrors
    {
        None = 0,
        NotOpened = 1,
        Timeout = 2,
        Tls = 4,
        ClosedByServer = 8,
        Answer = 16,
        Other = 32,
        Silent = 64,
    }

    private sealed record Workload(
        string TenantId,
        string ResourceId,
        string DeploymentId,
        string CellId,
        string ResourceGroupId,
        string ResourceType = "WebService"
    )
    {
        public Dictionary<string, string> Labels =>
            new()
            {
                [PoleMetadataKeys.TenantId] = TenantId,
                [PoleMetadataKeys.ResourceGroupId] = ResourceGroupId,
                [PoleMetadataKeys.ResourceId] = ResourceId,
                [PoleMetadataKeys.ResourceDeploymentId] = DeploymentId,
                [PoleMetadataKeys.RuntimeCellId] = CellId,
                [PoleMetadataKeys.ResourceType] = ResourceType,
            };

        public static Workload Create(string tenantId) => new(
            tenantId,
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString());
    }

    private sealed record SinkGroup(
        string Destination,
        string Signal,
        string Name,
        int Count,
        IReadOnlyDictionary<string, string?> Identity,
        IReadOnlyList<string> Claimed
    );

    private sealed record SinkNumbers(
        int Unique,
        int Total,
        int Last
    );

    private sealed record SinkState(
        IReadOnlyList<SinkGroup> Groups,
        IReadOnlyDictionary<string, SinkNumbers> Numbers,
        IReadOnlyDictionary<string, double> Slowest,
        IReadOnlyDictionary<string, int> Finals,
        IReadOnlyDictionary<string, int> Earliest
    )
    {
        public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public int Count(
            string destination,
            string podUid,
            string kind) => Groups
            .Where(group => group.Destination == destination && $"{group.Signal}/{group.Name}" == kind &&
                group.Identity["k8s.pod.uid"] == podUid)
            .Sum(group => group.Count);
    }
}
