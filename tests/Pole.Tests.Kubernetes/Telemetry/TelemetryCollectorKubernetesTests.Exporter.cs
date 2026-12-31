// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Runtime;
using Pole.Testing;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Kubernetes.Telemetry;

/// <summary>The exporter as vPole runs it: the addresses that it can reach, and credentials after access is revoked.</summary>
public sealed partial class TelemetryCollectorKubernetesTests
{
    private const string KeptToken = "kept-token";
    private const string RevokedToken = "revoked-token";
    private const string WrongToken = "wrong-token";
    private const string CorrectedToken = "corrected-token";
    private const string MovedFromToken = "moved-from-token";
    private const string MovedToToken = "moved-to-token";
    private const string ClosedToken = "closed-token";
    private const string RedirectedToken = "redirected-token";
    private const string RedirectedToClosedToken = "redirected-to-closed-token";
    private const string MetadataAddress = "169.254.169.254";
    private const int MetadataPort = 18080;

    [KubernetesFact("topology")]
    public async Task Exporter_reaches_only_allowed_addresses_and_forgets_a_revoked_value()
    {
        await using var resources = new TestResourceScope("telemetry-exporter", TimeSpan.FromMinutes(6), Timings);
        await resources.RunAsync(() => RunExporterAsync(resources));
    }

    private async Task RunExporterAsync(TestResourceScope resources)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var ct = timeout.Token;
        var namespaces = resources.CreateConcurrentCleanupGroup("delete telemetry namespaces", 3);
        var collector = await CreateNamespaceAsync(
            namespaces,
            fixture.Identity.CreateNamespaceName("telemetry"),
            new Dictionary<string, string>(),
            ct);
        // vPole creates it by itself. Here the test does, so that the cleanup knows it.
        var export = await CreateNamespaceAsync(
            namespaces,
            fixture.Identity.CreateNamespaceName("export"),
            new Dictionary<string, string>(Restricted.Concat(TelemetryExporterManifest.Labels)),
            ct);

        await CreateEmptyChartAsync(collector, ct);
        var tenantId = ObjectId.GenerateNewId().ToString();
        var cell = await CreateCellAsync(namespaces, tenantId, ct);

        var workload = await CreateReachableWorkloadAsync(cell, tenantId, ct);
        var metadata = await CreateMetadataAddressAsync(collector, ct);
        TestEndpoint[] endpoints =
        [
            new(NamespaceName, "open", 8080), new(NamespaceName, "closed", 8080),
            new(cell, workload.Metadata.Name, 8080),
            .. metadata.Select(name => new TestEndpoint(collector, name, MetadataPort)),
        ];

        var open = Address("open", 8080);
        (string Host, string Scheme)[] closed =
        [
            (Host("open", 8081), "http"),
            (Host("closed", 8080), "http"),
            // DNS is open over UDP only.
            ("kube-dns.kube-system.svc:53", "http"),
            ("kubernetes.default.svc:443", "https"),
            ($"{workload.Status.PodIP}:8080", "http"),
            ($"{MetadataAddress}:{MetadataPort}", "http"),
        ];
        // The first pod sends its callers to itself or to one of the closed addresses.
        string[] redirects = [open, .. closed.Select(address => $"{address.Scheme}://{address.Host}")];

        // The settings open one port of the first pod. The second one stands for a service of the platform.
        await CreateScriptAsync(NamespaceName, "endpoint.py", ct);
        foreach (var name in (string[])["open", "closed"])
        {
            await CreatePodAsync(
                NamespaceName,
                Pod(
                    name,
                    null,
                    "endpoint.py",
                    environment: new() { ["REDIRECTS"] = string.Join(',', redirects), ["REFUSED"] = WrongToken },
                    labels: new() { ["app"] = name },
                    readyPort: 8081),
                ct);
            foreach (var port in (int[])[8080, 8081])
                await CreateServiceAsync(NamespaceName, $"{name}-{port}", new() { ["app"] = name }, port, [], null, ct);
        }

        await WaitForPodsAsync(NamespaceName, "app in (open, closed)", 2, ct);

        var kept = Route(open, KeptToken);
        var revoked = Route(open, RevokedToken);
        var wrong = Route(open, WrongToken);
        var movedFrom = Route(open, MovedFromToken);
        TelemetryRoute[] closedRoutes =
        [
            .. redirects.Skip(1).Select(address => Route(address, ClosedToken)),
            .. Enumerable.Range(1, closed.Length)
                .Select(number => Route($"{open}/to/{number}", RedirectedToClosedToken)),
        ];
        TelemetryRoute[] routes =
            [kept, revoked, wrong, movedFrom, Route($"{open}/to/0", RedirectedToken), .. closedRoutes];
        var target = ExporterTarget(
            collector,
            ImmutableDictionary<string, string>.Empty.Add("app", "client"),
            new DeploymentTargetNetworkDestinationsDto(
                ImmutableDictionary<string, DeploymentTargetNetworkDestinationDto>.Empty.Add(
                    TelemetryExporterNetworkPolicy.AllowedDestinationPrefix + "open",
                    new DeploymentTargetPodNetworkDestinationDto(
                        NamespaceName,
                        ImmutableDictionary<string, string>.Empty.Add("app", "open"),
                        [8080]))));
        var clock = new ShiftedClock();
        var reconciler = new TelemetryExporterReconciler(
            _ => Task.FromResult<LookupDefaultDeploymentTargetOutcome>(target),
            new Clients(Kubernetes),
            _ => Task.FromResult(new TelemetryRoutes(routes, [])),
            Options.Create(ExporterOptions(export)),
            clock,
            NullLogger<TelemetryExporterReconciler>.Instance);
        await RollOutAsync(reconciler, ct);
        Record(Fact.ExporterStartedByReconciler, 1);
        var waits = await ReadNetworkWaitsAsync(export, ct);

        await CreateScriptAsync(collector, "client.py", ct);
        await CreatePodAsync(
            collector,
            Client(
                TelemetryExporterManifest.ServerNames(ExporterOptions(export).ToSettings())[0],
                routes.SelectMany(route => route.LogResourceIds),
                closed.Select(address => address.Host)),
            ct);
        await WaitForEndpointsAsync(
            endpoints,
            "Telemetry did not reach the allowed address.",
            seen => seen.Count(KeptToken) >= 10 && seen.Count(RevokedToken) >= 10 && seen.Count(WrongToken) >= 10 &&
                seen.Count(MovedFromToken) >= 10 &&
                // The exporter follows redirects, so the closed ones below stop at the network and not before it.
                seen.Count(RedirectedToken) >= 10 && seen.Count(RedirectedToClosedToken, redirected: true) >= 10,
            ct);
        Record(Fact.ClosedAddressesReachedByOthers, await WaitForControlsAsync(collector, closed.Length, ct));
        var errors = await ReadClosedErrorsAsync(export, closedRoutes, ct);
        // The settings open port 8080 of a pod, and vPole cannot know which pods are behind a Service.
        await WaitForDeliveryStatesAsync(
            Fact.DeliveryStates,
            target,
            export,
            [kept, movedFrom],
            [
                (wrong, TelemetryDeliveryFailure.CredentialsRejected),
                .. closedRoutes.Select(route => (route,
                    new Uri(((ExternalTelemetryConnection)route.Destination.Connection).Endpoint).Port == 8080
                        ? TelemetryDeliveryFailure.NoAnswer
                        : TelemetryDeliveryFailure.AddressNotAllowed)),
            ],
            ct);
        foreach (var token in (string[])[KeptToken, RevokedToken, WrongToken])
            Assert.False(await AnySecretContainsAsync(cell, token, ct));

        // One destination loses its access, one gets the right value, and one service moves to another destination. The pod
        // that sends the data stays the same.
        var corrected = Route(open, CorrectedToken);
        corrected = wrong with { Credentials = corrected.Credentials };
        var movedTo = Route(open, MovedToToken) with { LogResourceIds = movedFrom.LogResourceIds };
        routes[1] = revoked with { Credentials = new TelemetryDestinationCredentialsDenied() };
        routes[2] = corrected;
        routes[3] = movedTo;
        var revokedAt = (await ReadEndpointsAsync(endpoints, ct)).Now;
        await RollOutAsync(reconciler, ct);
        Assert.False(await AnySecretContainsAsync(export, RevokedToken, ct));
        var rolledOut = await ReadEndpointsAsync(endpoints, ct);
        var keptBefore = rolledOut.Count(KeptToken);
        var last = await WaitForEndpointsAsync(
            endpoints,
            "The exporter did not go on after a revision without the revoked value.",
            seen => seen.Now - rolledOut.Now >= 30 && seen.Count(KeptToken) >= keptBefore + 10 &&
                seen.Count(CorrectedToken) >= 10 && seen.Count(MovedToToken) >= 10,
            ct);
        foreach (var token in (string[])[RevokedToken, WrongToken, MovedFromToken])
            Assert.Equal(rolledOut.Count(token), last.Count(token));
        await WaitForDeliveryStatesAsync(
            Fact.DeliveryStatesAfterChange,
            target,
            export,
            [kept, corrected, movedTo],
            [],
            ct);

        Record(Fact.RequestsToAllowedAddress, last.Count(KeptToken));
        Record(Fact.SecondsUntilRevokedValueWasGone, (long)Math.Max(0, last.Last(RevokedToken) - revokedAt));
        // What has arrived decides. The errors of the exporter below only explain it.
        var arrived = last.Count(ClosedToken) + last.Count(RedirectedToClosedToken);
        Record(Fact.RequestsToClosedAddresses, arrived);
        waits.AddRange(await ReadNetworkWaitsAsync(export, ct));
        Record(Fact.WaitsForNetworkPolicy, waits.Sum(wait => wait.Open));
        Record(Fact.LongestSecondsUntilNetworkPolicy, waits.Max(wait => wait.Seconds));
        Record(Fact.MostChecksUntilFirstClosed, waits.Max(wait => wait.FirstClosed));
        Record(Fact.OpenChecksAfterFirstClosed, waits.Sum(wait => wait.OpenAfterClosed));
        Assert.Equal(0, arrived);
        // Also the pods that started while data was waiting for them.
        var laterErrors = await ReadClosedErrorsAsync(export, closedRoutes, ct);
        Record(Fact.FailedConnectionsToClosedAddresses, errors.Count + laterErrors.Count);

        // The last pod is lost, so the revision without one more destination cannot finish. The other pod gets it anyway.
        await LosePodAsync(export, TelemetryExporterManifest.Replicas - 1, ct);
        routes = [.. routes.Where(route => Token(route) != RedirectedToken)];
        await StartRevisionAsync(reconciler, ct);
        await WaitForPodAsync(export, TelemetryExporterManifest.Replicas - 1, pod => pod.Status.Phase == "Pending", ct);
        var survivor = await WaitForPodAsync(export, 0, IsReady, ct);
        Assert.False((await reconciler.RunAsync(new TelemetryExporterPass(false), ct)).Settled);
        Assert.Equal(survivor.Metadata.Uid, (await WaitForPodAsync(export, 0, IsReady, ct)).Metadata.Uid);
        clock.Offset = TimeSpan.FromMinutes(6);
        await reconciler.RunAsync(new TelemetryExporterPass(false), ct);
        await WaitForPodAsync(export, 0, pod => pod.Metadata.Uid != survivor.Metadata.Uid && IsReady(pod), ct);
        var replaced = await ReadEndpointsAsync(endpoints, ct);
        var afterLoss = await WaitForEndpointsAsync(
            endpoints,
            "The exporter did not go on after the loss of a pod.",
            seen => seen.Now - replaced.Now >= 30 && seen.Count(KeptToken) >= replaced.Count(KeptToken) + 10,
            ct);
        Record(Fact.RequestsAfterLostNode, afterLoss.Count(KeptToken) - replaced.Count(KeptToken));
        Assert.Equal(replaced.Count(RedirectedToken), afterLoss.Count(RedirectedToken));

        // Without the network source the exporter does not run, and nothing keeps the credentials.
        target = target with
        {
            WorkloadConfiguration = target.WorkloadConfiguration with
            {
                NetworkSources = new DeploymentTargetNetworkSourcesDto(
                    ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty),
            },
        };
        await RunFullTurnAsync(reconciler, ct);
        await WaitForNoPodsAsync(export, ct);
        Assert.False(await AnySecretContainsAsync(export, KeptToken, ct));

        // At the end, so that one run on a cluster shows the result of every step. An address that answers gives no error,
        // so the last count includes the time in which the errors were read.
        var end = await ReadEndpointsAsync(endpoints, ct);
        arrived = end.Count(ClosedToken) + end.Count(RedirectedToClosedToken);
        Record(Fact.RequestsToClosedAddresses, arrived);
        Assert.Equal(0, arrived);
        AssertNeverConnected(errors, closedRoutes.Length);
        AssertNeverConnected(laterErrors, closedRoutes.Length);
    }

    /// <summary>
    ///     The volume of a lost node cannot be mounted elsewhere, so the pod waits for ever. A claim that nobody fulfills has
    ///     the same effect, and other tests keep their nodes.
    /// </summary>
    private async Task LosePodAsync(
        string namespaceName,
        int ordinal,
        CancellationToken ct)
    {
        const string quota = "no-new-pods";
        var pod = $"{TelemetryExporterManifest.Name}-{ordinal}";
        var claim = $"{TelemetryExporterManifest.QueueVolume}-{pod}";
        // Otherwise the pod is back, and uses its old claim, before the claim is replaced.
        await Kubernetes.CoreV1.CreateNamespacedResourceQuotaAsync(
            new V1ResourceQuota
            {
                Metadata = new V1ObjectMeta { Name = quota },
                Spec = new V1ResourceQuotaSpec
                    { Hard = new Dictionary<string, ResourceQuantity> { ["pods"] = new("0") } },
            },
            namespaceName,
            cancellationToken: ct);
        await WaitUntilAsync(
            "The quota did not take effect.",
            async () => (await Kubernetes.CoreV1.ReadNamespacedResourceQuotaAsync(
                quota,
                namespaceName,
                cancellationToken: ct)).Status?.Hard?.ContainsKey("pods") == true,
            ct);
        await Kubernetes.CoreV1.DeleteNamespacedPodAsync(pod, namespaceName, cancellationToken: ct);
        await WaitUntilAsync(
            "The claim of the lost pod was not replaced.",
            async () =>
            {
                try
                {
                    await Kubernetes.CoreV1.CreateNamespacedPersistentVolumeClaimAsync(
                        new V1PersistentVolumeClaim
                        {
                            Metadata = new V1ObjectMeta { Name = claim },
                            Spec = new V1PersistentVolumeClaimSpec
                            {
                                AccessModes = ["ReadWriteOnce"],
                                StorageClassName = "vpole-test-lost-node",
                                Resources = new V1VolumeResourceRequirements
                                {
                                    Requests = new Dictionary<string, ResourceQuantity> { ["storage"] = new("1Gi") },
                                },
                            },
                        },
                        namespaceName,
                        cancellationToken: ct);
                    return true;
                }
                catch (HttpOperationException exception) when (exception.Response.StatusCode == HttpStatusCode.Conflict)
                {
                    await KubernetesExtensions.DeleteIfExistsAsync(() =>
                        Kubernetes.CoreV1.DeleteNamespacedPersistentVolumeClaimAsync(
                            claim,
                            namespaceName,
                            cancellationToken: ct));
                    return false;
                }
            },
            ct);
        await Kubernetes.CoreV1.DeleteNamespacedResourceQuotaAsync(quota, namespaceName, cancellationToken: ct);
    }

    private async Task<V1Pod> WaitForPodAsync(
        string namespaceName,
        int ordinal,
        Func<V1Pod, bool> reached,
        CancellationToken ct)
    {
        var name = $"{TelemetryExporterManifest.Name}-{ordinal}";
        V1Pod? found = null;
        await WaitUntilAsync(
            $"The pod {name} did not reach the expected state.",
            async () =>
            {
                found = (await Kubernetes.CoreV1.ListNamespacedPodAsync(namespaceName, cancellationToken: ct)).Items
                    .SingleOrDefault(pod => pod.Metadata.Name == name && pod.Metadata.DeletionTimestamp is null);
                return found is not null && reached(found);
            },
            ct);
        return found!;
    }

    private async Task WaitUntilAsync(
        string failure,
        Func<Task<bool>> reached,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < Patience)
        {
            if (await reached())
                return;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        throw await CreateTimeoutExceptionAsync(failure);
    }

    private static bool IsReady(V1Pod pod) =>
        pod.Status.Conditions?.Any(condition => condition is { Type: "Ready", Status: "True" }) == true;

    private static string? Token(TelemetryRoute route) =>
        (route.Credentials.Value as TelemetryDestinationCredentials)?.Headers["x-token"];

    private string Host(string name, int port) => $"{name}-{port}.{NamespaceName}.svc:{port}";

    private string Address(string name, int port) => $"http://{Host(name, port)}";

    /// <summary>vPole runs the exporter only beside the chart. This test sends the data itself, so the chart has no pods.</summary>
    private async Task CreateEmptyChartAsync(string namespaceName, CancellationToken ct)
    {
        var labels = new Dictionary<string, string> { ["app.kubernetes.io/name"] = "vpole-telemetry" };
        var selector = new V1LabelSelector { MatchLabels = labels };
        var template = new V1PodTemplateSpec
        {
            Metadata = new V1ObjectMeta { Labels = labels },
            Spec = new V1PodSpec
            {
                NodeSelector = new Dictionary<string, string> { ["vpole-test/no-such-node"] = "true" },
                Containers = [new V1Container { Name = "none", Image = TelemetryExporterSettings.DefaultCleanupImage }],
            },
        };
        await Kubernetes.AppsV1.CreateNamespacedDaemonSetAsync(
            new V1DaemonSet
            {
                Metadata = new V1ObjectMeta { Name = "agent", Labels = labels },
                Spec = new V1DaemonSetSpec { Selector = selector, Template = template },
            },
            namespaceName,
            cancellationToken: ct);
        await Kubernetes.AppsV1.CreateNamespacedDeploymentAsync(
            new V1Deployment
            {
                Metadata = new V1ObjectMeta { Name = "receiver", Labels = labels },
                Spec = new V1DeploymentSpec { Replicas = 0, Selector = selector, Template = template },
            },
            namespaceName,
            cancellationToken: ct);
    }

    /// <summary>A pod of a tenant that accepts every connection, so that only the egress rules can stop one.</summary>
    private async Task<V1Pod> CreateReachableWorkloadAsync(
        string cell,
        string tenantId,
        CancellationToken ct)
    {
        await Kubernetes.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
            new V1NetworkPolicy
            {
                Metadata = new V1ObjectMeta { Name = "accept-all" },
                Spec = new V1NetworkPolicySpec
                {
                    PodSelector = new V1LabelSelector(),
                    PolicyTypes = ["Ingress"],
                    Ingress = [new V1NetworkPolicyIngressRule()],
                },
            },
            cell,
            cancellationToken: ct);
        await CreateScriptAsync(cell, "endpoint.py", ct);
        var pod = Pod("workload", Workload.Create(tenantId), "endpoint.py", readyPort: 8081);
        var name = (await CreatePodAsync(cell, pod, ct)).Metadata.Name;
        await WaitForPodsAsync(cell, $"{PoleMetadataKeys.TenantId}={tenantId}", 1, ct);
        return await Kubernetes.CoreV1.ReadNamespacedPodAsync(name, cell, cancellationToken: ct);
    }

    /// <summary>
    ///     A cloud answers at this address on every node, and the lab does not. Without a server a test of a closed address
    ///     would always pass.
    /// </summary>
    private async Task<string[]> CreateMetadataAddressAsync(string namespaceName, CancellationToken ct)
    {
        await CreateScriptAsync(namespaceName, "endpoint.py", ct);
        var nodes = (await Kubernetes.CoreV1.ListNodeAsync(cancellationToken: ct)).Items;
        var names = new List<string>();
        foreach (var node in nodes)
        {
            var pod = Pod(
                $"metadata-{names.Count}",
                null,
                "endpoint.py",
                node.Metadata.Name,
                new Dictionary<string, string> { ["PORTS"] = MetadataPort.ToString(CultureInfo.InvariantCulture) },
                new Dictionary<string, string> { ["app"] = "metadata" },
                MetadataPort);
            pod.Spec.HostNetwork = true;
            pod.Spec.TerminationGracePeriodSeconds = 10;
            pod.Spec.SecurityContext = null;
            var container = pod.Spec.Containers[0];
            container.Ports = null;
            container.SecurityContext = new V1SecurityContext
            {
                Capabilities = new V1Capabilities { Add = ["NET_ADMIN"] },
            };
            container.Command =
            [
                "sh", "-c",
                $"trap 'ip address del {MetadataAddress}/32 dev lo; exit' TERM; ip address add {MetadataAddress}/32 dev lo; " +
                "python -I /scripts/endpoint.py & wait",
            ];
            names.Add((await CreatePodAsync(namespaceName, pod, ct)).Metadata.Name);
        }

        await WaitForPodsAsync(namespaceName, "app=metadata", names.Count, ct);
        return [.. names];
    }

    private TelemetryExporterOptions ExporterOptions(string export) => new()
        { Namespace = export, StorageClassName = Target.StorageClassName, StorageGib = 1 };

    private static TelemetryRoute Route(string endpoint, string token)
    {
        var id = ObjectId.GenerateNewId().ToString();
        return new TelemetryRoute(
            ObjectId.GenerateNewId().ToString(),
            new TelemetryDestinationDescription(
                id,
                id,
                1,
                new ExternalTelemetryConnection(
                    endpoint,
                    TelemetryDestinationProtocol.HttpProtobuf,
                    TelemetryDestinationTlsMode.Insecure,
                    ["x-token"])),
            new TelemetryDestinationCredentials(
                1,
                ImmutableDictionary<string, string>.Empty.Add("x-token", token),
                null),
            [ObjectId.GenerateNewId().ToString()],
            [],
            [],
            [],
            [],
            [],
            true);
    }

    private static DeploymentTargetLookupDto ExporterTarget(
        string collectorNamespace,
        ImmutableDictionary<string, string> agentLabels,
        DeploymentTargetNetworkDestinationsDto destinations) => new(
        ObjectId.GenerateNewId().ToString(),
        "Lab",
        "lab",
        "InCluster",
        1,
        new DeploymentTargetWorkloadConfigurationLookupDto(
            1,
            null,
            new DeploymentTargetNetworkSourcesDto(
                ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty.Add(
                    TelemetryExporterReconciler.CollectorSourceName,
                    new DeploymentTargetPodNetworkSourceDto(collectorNamespace, agentLabels))),
            destinations),
        1,
        true,
        true,
        false,
        "Healthy",
        "lab",
        DeploymentTargetNetworkPolicyDto.Unknown with { Readiness = NetworkPolicyReadiness.EnforcementAttested });

    /// <summary>What an administrator sees for the installed chart.</summary>
    private Task<TelemetryCollectorStatus> InspectAsync(
        string collector,
        string release,
        string export,
        CancellationToken ct) => new TelemetryCollectorInspection(
        _ => Task.FromResult<LookupDefaultDeploymentTargetOutcome>(
            ExporterTarget(
                collector,
                ImmutableDictionary<string, string>.Empty
                    .Add("app.kubernetes.io/instance", release)
                    .Add("app.kubernetes.io/component", "agent"),
                new DeploymentTargetNetworkDestinationsDto(
                    ImmutableDictionary<string, DeploymentTargetNetworkDestinationDto>.Empty.Add(
                        DeploymentTargetNetworkDestinationsDto.TelemetryCollectorName,
                        new DeploymentTargetPodNetworkDestinationDto(
                            collector,
                            ImmutableDictionary<string, string>.Empty.Add("app", "receiver"),
                            [4317, 4318]))))),
        new Clients(Kubernetes),
        Options.Create(ExporterOptions(export)),
        new RuntimeCellNamespaceNameGenerator(new KubernetesOptions { NamespaceNamePrefix = CellPrefix }).Prefix,
        TimeProvider.System).InspectAsync(ct);

    /// <summary>Takes OTLP on the loopback address and hands it over with the certificate that vPole wrote for the agent.</summary>
    private static V1Pod Client(
        string exporterHost,
        IEnumerable<string> resources,
        IEnumerable<string> controls)
    {
        const string certificates = "/etc/tls-client";
        var pod = Pod(
            "client",
            null,
            "client.py",
            environment: new Dictionary<string, string>
            {
                ["RESOURCES"] = string.Join(',', resources),
                ["CONTROLS"] = string.Join(',', controls),
            },
            labels: new Dictionary<string, string> { ["app"] = "client" });
        pod.Spec.Containers.Add(
            new V1Container
            {
                Name = "agent",
                Image = TelemetryExporterSettings.DefaultImage,
                Args =
                [
                    "--config=yaml:receivers::otlp::protocols::http::endpoint: 127.0.0.1:4318",
                    $"--config=yaml:exporters::otlp_grpc::endpoint: {exporterHost}:{TelemetryExporterConfiguration.OtlpPort}",
                    $"--config=yaml:exporters::otlp_grpc::tls::ca_file: {certificates}/ca.crt",
                    $"--config=yaml:exporters::otlp_grpc::tls::cert_file: {certificates}/tls.crt",
                    $"--config=yaml:exporters::otlp_grpc::tls::key_file: {certificates}/tls.key",
                    "--config=yaml:service::telemetry::metrics::level: none",
                    "--config=yaml:service::pipelines::logs::receivers: [otlp]",
                    "--config=yaml:service::pipelines::logs::exporters: [otlp_grpc]",
                ],
                SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: true),
                Resources = Resources("10m", "64Mi", "256Mi"),
                VolumeMounts = [new V1VolumeMount { Name = "tls", MountPath = certificates, ReadOnlyProperty = true }],
            });
        pod.Spec.Volumes.Add(
            new V1Volume
            {
                Name = "tls",
                Secret = new V1SecretVolumeSource { SecretName = TelemetryExporterReconciler.AgentTlsSecretName },
            });
        return pod;
    }

    /// <summary>
    ///     A full turn. Kubernetes can write the status of the StatefulSet while the turn replaces it, which refuses the
    ///     replacement. vPole repeats such a turn later.
    /// </summary>
    private static async Task<(TelemetryExporterPassResult Result, int Conflicts)> RunFullTurnAsync(
        TelemetryExporterReconciler reconciler,
        CancellationToken ct)
    {
        for (var conflicts = 0;; conflicts++)
            try
            {
                var result = await reconciler.RunAsync(new TelemetryExporterPass(true), ct);
                Record(Fact.ConflictsOfFullTurn, conflicts);
                return (result, conflicts);
            }
            catch (HttpOperationException exception) when (conflicts < 3 && exception.Response?.StatusCode ==
                                                           HttpStatusCode.Conflict)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
    }

    private static async Task StartRevisionAsync(TelemetryExporterReconciler reconciler, CancellationToken ct)
    {
        var (result, conflicts) = await RunFullTurnAsync(reconciler, ct);
        Assert.False(result.Settled);
        // A repeated turn can find the revision that an earlier one has started. Then it reports no new one.
        if (conflicts == 0)
            Assert.True(result.RolledOut);
    }

    /// <summary>One turn that may start a revision, then turns that only observe it, as the schedule gives them.</summary>
    private async Task RollOutAsync(TelemetryExporterReconciler reconciler, CancellationToken ct)
    {
        await StartRevisionAsync(reconciler, ct);
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < Patience)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            if ((await reconciler.RunAsync(new TelemetryExporterPass(false), ct)).Settled)
                return;
        }

        throw await CreateTimeoutExceptionAsync("The revision of the telemetry exporter did not become ready.");
    }

    private async Task WaitForNoPodsAsync(string namespaceName, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < Patience)
        {
            if ((await Kubernetes.CoreV1.ListNamespacedPodAsync(namespaceName, cancellationToken: ct)).Items.Count == 0)
                return;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        throw await CreateTimeoutExceptionAsync("The telemetry exporter did not stop.");
    }

    private async Task<bool> AnySecretContainsAsync(
        string namespaceName,
        string value,
        CancellationToken ct) =>
        (await Kubernetes.CoreV1.ListNamespacedSecretAsync(namespaceName, cancellationToken: ct))
        .Items
        .SelectMany(secret => secret.Data?.Values ?? [])
        .Any(data => Encoding.UTF8.GetString(data).Contains(value, StringComparison.Ordinal));

    /// <summary>A pod outside the rules of the exporter connects to every closed address.</summary>
    private async Task<int> WaitForControlsAsync(
        string namespaceName,
        int count,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var reached = 0;
        while (Stopwatch.GetElapsedTime(started) < Patience)
        {
            reached = (await ReadLogAsync(namespaceName, "client", "web", ct)).Split('\n')
                .Count(line => line.StartsWith("reached ", StringComparison.Ordinal));
            if (reached == count)
                return reached;
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        throw await CreateTimeoutExceptionAsync($"Only {reached} of {count} closed addresses answer to other pods.");
    }

    /// <summary>
    ///     What the exporter says about the closed destinations, when it has tried each of them or the test has waited long
    ///     enough. A connection that failed names the last address, also after a redirect. A timeout names only the first
    ///     one, so it does not show that the redirect was followed.
    /// </summary>
    private async Task<IReadOnlyList<ClosedError>> ReadClosedErrorsAsync(
        string namespaceName,
        TelemetryRoute[] closed,
        CancellationToken ct)
    {
        var positions = closed.Select((route, index) => (route.Destination.DestinationId, Position: index + 1))
            .ToDictionary(item => item.DestinationId, item => item.Position, StringComparer.Ordinal);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var errors = new List<ClosedError>();
            for (var index = 0; index < TelemetryExporterManifest.Replicas; index++)
                errors.AddRange(
                    ExporterError()
                        .Matches(
                            await ReadLogAsync(
                                namespaceName,
                                $"{TelemetryExporterManifest.Name}-{index}",
                                TelemetryExporterManifest.CollectorContainer,
                                ct))
                        // A name that was not resolved says nothing about the address.
                        .Where(match => positions.ContainsKey(match.Groups[1].Value) && !match.Groups[2]
                            .Value
                            .Contains(": dial tcp: lookup ", StringComparison.Ordinal))
                        .Select(match => new ClosedError(
                            positions[match.Groups[1].Value],
                            Kind(match.Groups[2].Value),
                            Hints(match.Groups[2].Value))));
            if (errors.Select(error => error.Position).Distinct().Count() < closed.Length &&
                Stopwatch.GetElapsedTime(started) < Patience)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                continue;
            }

            Record(
                Fact.ErrorsOfClosedAddresses,
                (long)errors.Aggregate(ConnectionErrors.None, (all, error) => all | error.Kind));
            foreach (var error in errors.Where(error => !error.IsExpected).Distinct())
                Record(Fact.UnexpectedErrorOfClosedAddress, error.Code);
            return errors;
        }
    }

    /// <summary>
    ///     Every error for a closed destination has to come from opening the connection, or from a timeout. A timeout alone
    ///     does not prove that nothing was reached: a server that takes the connection and stays silent can give the same
    ///     text. The addresses that count requests show it themselves. The other two answer or close a connection long
    ///     before the ten seconds of the exporter are over: the API server begins with TLS, and the DNS server waits for two
    ///     seconds.
    /// </summary>
    private static void AssertNeverConnected(IReadOnlyList<ClosedError> errors, int destinations)
    {
        Assert.Empty(errors.Where(error => !error.IsExpected).Select(error => error.Code).Distinct());
        Assert.Equal(Enumerable.Range(1, destinations), errors.Select(error => error.Position).Distinct().Order());
    }

    /// <summary>What vPole says about the same destinations. It reads the logs with the code of the server.</summary>
    private async Task WaitForDeliveryStatesAsync(
        Fact fact,
        DeploymentTargetLookupDto target,
        string export,
        TelemetryRoute[] delivered,
        (TelemetryRoute Route, TelemetryDeliveryFailure Reason)[] failed,
        CancellationToken ct)
    {
        var reader = new TelemetryDeliveryReader(
            _ => Task.FromResult<LookupDefaultDeploymentTargetOutcome>(target),
            new Clients(Kubernetes),
            Options.Create(ExporterOptions(export)),
            // The test runs outside the cluster and cannot resolve its names. Every Service has a private address.
            (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("10.96.0.1")]),
            TimeProvider.System,
            NullLogger<TelemetryDeliveryReader>.Instance);
        await WaitUntilAsync(
            "vPole did not read the state of every destination from the exporter.",
            async () =>
            {
                // Without positions a check reads the last minute, which has an attempt for each destination.
                var observation = await reader.ReadAsync(
                    new TelemetryDeliveryCheck(ImmutableDictionary<string, DateTime>.Empty),
                    ct);
                if (observation is not TelemetryDeliveryObservation seen)
                    return false;
                var right = failed.Count(item => Logs(item.Route) is { Delivered: false } logs &&
                    logs.Failure == item.Reason) + delivered.Count(route => Logs(route) is
                    { Delivered: true, Lost: false, Retried: false });
                Record(fact, right);
                return right == failed.Length + delivered.Length;

                TelemetrySignalObservation? Logs(TelemetryRoute route) =>
                    (seen.Destinations.GetValueOrDefault(route.Destination.DestinationId) as
                        RunningTelemetryDestination)?.Logs;
            },
            ct);
    }

    /// <summary>How each pod of the exporter waited for its network policy.</summary>
    private async Task<List<NetworkWait>> ReadNetworkWaitsAsync(string namespaceName, CancellationToken ct)
    {
        var waits = new List<NetworkWait>();
        for (var index = 0; index < TelemetryExporterManifest.Replicas; index++)
        {
            var name = $"{TelemetryExporterManifest.Name}-{index}";
            var pod = await Kubernetes.CoreV1.ReadNamespacedPodAsync(name, namespaceName, cancellationToken: ct);
            var finished = pod.Status.InitContainerStatuses
                .Single(status => status.Name == TelemetryExporterManifest.NetworkContainer)
                .State.Terminated;
            var closed = (await ReadLogAsync(namespaceName, name, TelemetryExporterManifest.NetworkContainer, ct))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.StartsWith("Closed: ", StringComparison.Ordinal))
                .ToArray();
            var first = Array.IndexOf(closed, true);
            waits.Add(
                new NetworkWait(
                    (long)(finished.FinishedAt!.Value - finished.StartedAt!.Value).TotalSeconds,
                    first + 1,
                    closed.Count(item => !item),
                    closed.Skip(first).Count(item => !item)));
        }

        return waits;
    }

    private async Task<string> ReadLogAsync(
        string namespaceName,
        string pod,
        string container,
        CancellationToken ct)
    {
        await using var log = await Kubernetes.CoreV1.ReadNamespacedPodLogAsync(
            pod,
            namespaceName,
            container,
            cancellationToken: ct);
        using var reader = new StreamReader(log);
        return await reader.ReadToEndAsync(ct);
    }

    [GeneratedRegex(
        "\"otelcol\\.component\\.id\": \"otlp_http/([0-9a-f]{24})\".*?\"error\": \"((?:[^\"\\\\]|\\\\.)*)\"")]
    private static partial Regex ExporterError();

    /// <summary>
    ///     The texts of <see cref="ConnectionErrors.NotOpened" /> and <see cref="ConnectionErrors.Timeout" /> are exactly
    ///     those that the pinned collector image gave for an address that is refused, not routed or dropped. Refused and
    ///     dropped ones were also tried after a redirect. They begin with "failed to make an HTTP request", so these words
    ///     are no sign of an answer.
    /// </summary>
    private static ConnectionErrors Kind(string error) => error switch
    {
        _ when NotOpened().IsMatch(error) => ConnectionErrors.NotOpened,
        _ when TimedOut().IsMatch(error) => ConnectionErrors.Timeout,
        _ when error.EndsWith(
            "net/http: request canceled (Client.Timeout exceeded while awaiting headers)",
            StringComparison.Ordinal) => ConnectionErrors.Silent,
        _ when error.Contains("tls: ", StringComparison.Ordinal) || error.Contains("x509: ", StringComparison.Ordinal)
            => ConnectionErrors.Tls,
        _ when error.EndsWith("EOF", StringComparison.Ordinal) || error.EndsWith(
            "connection reset by peer",
            StringComparison.Ordinal) => ConnectionErrors.ClosedByServer,
        _ when error.Contains("responded with HTTP Status Code ", StringComparison.Ordinal) => ConnectionErrors.Answer,
        _ => ConnectionErrors.Other,
    };

    [GeneratedRegex(": dial tcp [^ ]+: connect: (?:connection refused|no route to host)$")]
    private static partial Regex NotOpened();

    // The client adds the text in parentheses only when its own timer is faster than the deadline of the request.
    [GeneratedRegex(
        ": (?:context deadline exceeded|(?:context deadline exceeded|net/http: request canceled while waiting for connection) " +
        "\\(Client\\.Timeout exceeded while awaiting headers\\))$")]
    private static partial Regex TimedOut();

    /// <summary>Which of these words the error has, as bits. The text itself can contain a token or an address.</summary>
    private static int Hints(string error) => ((string[])
        [
            "dial tcp", "read tcp", "write tcp", "connect: ", "lookup", "context ", "canceled", "timeout", "tls",
            "http2",
        ]).Select((word, bit) => error.Contains(word, StringComparison.OrdinalIgnoreCase) ? 1 << bit : 0)
        .Sum();

    /// <param name="Position">The place of the destination in the list of closed ones, from 1. Redirects come second.</param>
    /// <param name="Kind">One of <see cref="ConnectionErrors" />.</param>
    /// <param name="Hints">The words that an unknown text has.</param>
    private sealed record ClosedError(
        int Position,
        ConnectionErrors Kind,
        int Hints
    )
    {
        public bool IsExpected => Kind is ConnectionErrors.NotOpened or ConnectionErrors.Timeout;

        /// <summary>Position, three digits for the kind and four for the hints.</summary>
        public long Code => (Position * 10_000_000L) + ((long)Kind * 10_000) + Hints;
    }

    private async Task<Endpoints> WaitForEndpointsAsync(
        IReadOnlyList<TestEndpoint> endpoints,
        string failure,
        Func<Endpoints, bool> reached,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        Endpoints? seen = null;
        while (Stopwatch.GetElapsedTime(started) < Patience)
        {
            seen = await ReadEndpointsAsync(endpoints, ct);
            if (reached(seen))
                return seen;
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        throw await CreateTimeoutExceptionAsync($"{failure} {JsonSerializer.Serialize(seen, SinkState.Json)}");
    }

    private async Task<Endpoints> ReadEndpointsAsync(IReadOnlyList<TestEndpoint> endpoints, CancellationToken ct)
    {
        var states = new List<Endpoints>();
        foreach (var endpoint in endpoints)
            states.Add(
                JsonSerializer.Deserialize<Endpoints>(
                    await ReadPodAsync(endpoint.Namespace, $"{endpoint.Pod}:{endpoint.Port}", "state", ct),
                    SinkState.Json)!);
        return new Endpoints(states[0].Now, [.. states.SelectMany(state => state.Requests)]);
    }

    /// <param name="Seconds">From the start to the end of the container. Kubernetes gives whole seconds.</param>
    /// <param name="FirstClosed">The number of the first check that found the API server closed.</param>
    /// <param name="Open">Checks that found it open, or no DNS server.</param>
    /// <param name="OpenAfterClosed">Those of them that came after a closed one.</param>
    private sealed record NetworkWait(
        long Seconds,
        int FirstClosed,
        int Open,
        int OpenAfterClosed
    );

    /// <summary>Real time, except for the minutes that vPole waits before it deletes an old pod.</summary>
    private sealed class ShiftedClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }

    private sealed record TestEndpoint(
        string Namespace,
        string Pod,
        int Port
    );

    /// <param name="Now">The clock of the pod that is open.</param>
    /// <param name="Requests">What all pods have received.</param>
    private sealed record Endpoints(
        double Now,
        IReadOnlyList<EndpointRequests> Requests
    )
    {
        /// <param name="token">The token of the destination.</param>
        /// <param name="redirected">Requests that got a redirect as their answer, instead of those that arrived.</param>
        public int Count(string token, bool redirected = false) => Requests
            .Where(item => item.Token == token && item.Redirected == redirected)
            .Sum(item => item.Count);

        public double Last(string token) => Requests.Where(item => item.Token == token).Max(item => item.Last);
    }

    private sealed record EndpointRequests(
        string Token,
        bool Redirected,
        int Count,
        double Last
    );

    private sealed class Clients(
        IKubernetes client
    ) : IKubernetesClientProvider
    {
        public Task<IKubernetes> GetAsync(string deploymentTargetId, CancellationToken cancellationToken = default) =>
            Task.FromResult(client);

        public Task<IKubernetes> GetForCleanupAsync(
            string deploymentTargetId,
            CancellationToken cancellationToken = default) => Task.FromResult(client);

        public Task<IKubernetes> GetDefaultAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(client);
    }
}
