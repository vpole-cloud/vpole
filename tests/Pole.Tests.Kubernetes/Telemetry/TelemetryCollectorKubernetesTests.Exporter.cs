// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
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
    private const string ClosedToken = "closed-token";
    private const string ControlToken = "control-token";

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
        var namespaces = resources.CreateConcurrentCleanupGroup("delete telemetry namespaces", 2);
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

        // The settings open one port of one of these pods.
        await CreateScriptAsync(NamespaceName, "endpoint.py", ct);
        foreach (var name in (string[])["open", "closed"])
        {
            await CreatePodAsync(NamespaceName, Pod(name, null, "endpoint.py", labels: new() { ["app"] = name }), ct);
            foreach (var port in (int[])[8080, 8081])
                await CreateServiceAsync(NamespaceName, $"{name}-{port}", new() { ["app"] = name }, port, [], null, ct);
        }

        await WaitForPodsAsync(NamespaceName, "app in (open, closed)", 2, ct);
        var open = Address("open", 8080);
        string[] closed = [Address("open", 8081), Address("closed", 8080)];

        var kept = Route(open, KeptToken);
        var revoked = Route(open, RevokedToken);
        TelemetryRoute[] routes = [kept, revoked, .. closed.Select(address => Route(address, ClosedToken))];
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
        var reconciler = new TelemetryExporterReconciler(
            _ => Task.FromResult<LookupDefaultDeploymentTargetOutcome>(target),
            new Clients(Kubernetes),
            _ => Task.FromResult<IReadOnlyList<TelemetryRoute>>(routes),
            Options.Create(ExporterOptions(export)),
            TimeProvider.System,
            NullLogger<TelemetryExporterReconciler>.Instance);
        await RollOutAsync(reconciler, ct);
        Record(Fact.ExporterStartedByReconciler, 1);

        await CreateScriptAsync(collector, "client.py", ct);
        await CreatePodAsync(
            collector,
            Client(
                TelemetryExporterManifest.ServerNames(ExporterOptions(export).ToSettings())[0],
                routes.SelectMany(route => route.LogResourceIds),
                closed),
            ct);
        await WaitForEndpointsAsync(
            "Telemetry did not reach the allowed address.",
            seen => seen.Count(KeptToken) >= 10 && seen.Count(RevokedToken) >= 10 &&
                closed.All(address => seen.CountAt(address, ControlToken) >= 10),
            ct);

        routes[1] = revoked with { Credentials = new TelemetryDestinationCredentialsDenied() };
        var revokedAt = (await ReadEndpointsAsync(ct)).Now;
        await RollOutAsync(reconciler, ct);
        Assert.False(await AnySecretContainsAsync(export, RevokedToken, ct));
        var rolledOut = await ReadEndpointsAsync(ct);
        var keptBefore = rolledOut.Count(KeptToken);
        var last = await WaitForEndpointsAsync(
            "The exporter did not go on after a revision without the revoked value.",
            seen => seen.Now - rolledOut.Now >= 30 && seen.Count(KeptToken) >= keptBefore + 10,
            ct);
        Assert.Equal(rolledOut.Count(RevokedToken), last.Count(RevokedToken));

        Record(Fact.RequestsToAllowedAddress, last.Count(KeptToken));
        Record(Fact.RequestsToClosedAddresses, last.Count(ClosedToken));
        Record(Fact.ControlRequestsToClosedAddresses, closed.Sum(address => last.CountAt(address, ControlToken)));
        Record(Fact.SecondsUntilRevokedValueWasGone, (long)Math.Max(0, last.Last(RevokedToken) - revokedAt));
        Assert.Equal(0, last.Count(ClosedToken));

        // Without the network source the exporter does not run, and nothing keeps the credentials.
        target = target with
        {
            WorkloadConfiguration = target.WorkloadConfiguration with
            {
                NetworkSources = new DeploymentTargetNetworkSourcesDto(
                    ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty),
            },
        };
        await reconciler.RunAsync(new TelemetryExporterPass(true), ct);
        await WaitForNoPodsAsync(export, ct);
        Assert.False(await AnySecretContainsAsync(export, KeptToken, ct));
    }

    private string Address(string name, int port) => $"http://{name}-{port}.{NamespaceName}.svc:{port}";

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
            []);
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
                DeploymentTargetNetworkDestinationsDto.None)),
        new Clients(Kubernetes),
        Options.Create(ExporterOptions(export)),
        new ConfigurationBuilder()
            .AddInMemoryCollection([KeyValuePair.Create("kubernetes:NamespaceNamePrefix", (string?)CellPrefix)])
            .Build(),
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
                ["TOKEN"] = ControlToken,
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

    /// <summary>One turn that may start a revision, then turns that only observe it, as the schedule gives them.</summary>
    private async Task RollOutAsync(TelemetryExporterReconciler reconciler, CancellationToken ct)
    {
        Assert.Equal(
            new TelemetryExporterPassResult(true, false),
            await reconciler.RunAsync(new TelemetryExporterPass(true), ct));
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

    private async Task<Endpoints> WaitForEndpointsAsync(
        string failure,
        Func<Endpoints, bool> reached,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        Endpoints? seen = null;
        while (Stopwatch.GetElapsedTime(started) < Patience)
        {
            seen = await ReadEndpointsAsync(ct);
            if (reached(seen))
                return seen;
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        throw await CreateTimeoutExceptionAsync($"{failure} {JsonSerializer.Serialize(seen, SinkState.Json)}");
    }

    private async Task<Endpoints> ReadEndpointsAsync(CancellationToken ct)
    {
        var pods = new List<EndpointState>();
        foreach (var name in (string[])["open", "closed"])
            pods.Add(
                JsonSerializer.Deserialize<EndpointState>(
                    await ReadPodAsync($"{name}:8080", "state", ct),
                    SinkState.Json)!);
        return new Endpoints(
            pods[0].Now,
            [
                .. pods.Zip(["open", "closed"])
                    .SelectMany(pod => pod.First.Requests.Select(requests =>
                        new EndpointRequests(Address(pod.Second, requests.Port), requests))),
            ]);
    }

    /// <param name="Now">The clock of the pod that is open.</param>
    /// <param name="Requests">Requests by address and token.</param>
    private sealed record Endpoints(
        double Now,
        IReadOnlyList<EndpointRequests> Requests
    )
    {
        public int Count(string token) => Of(token).Sum(item => item.Requests.Count);

        public int CountAt(string address, string token) =>
            Of(token).Where(item => item.Address == address).Sum(item => item.Requests.Count);

        public double Last(string token) => Of(token).Max(item => item.Requests.Last);

        private IEnumerable<EndpointRequests> Of(string token) => Requests.Where(item => item.Requests.Token == token);
    }

    private sealed record EndpointRequests(
        string Address,
        PortRequests Requests
    );

    private sealed record PortRequests(
        int Port,
        string Token,
        int Count,
        double Last
    );

    private sealed record EndpointState(
        double Now,
        IReadOnlyList<PortRequests> Requests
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
