// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Runtime;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Features.Telemetry.Tests;

public sealed class TelemetryDeliveryReaderTests
{
    private const string Collector = "vpole-telemetry";
    private const string Retry = "Exporting failed. Will retry the request after interval.";
    private const string Drop = "Exporting failed. Dropping data.";

    private const string Http
        = "error exporting items, request to https://a.example/v1/logs responded with HTTP Status Code ";

    private readonly Clock clock = new();
    private readonly FakeKubernetesApi cluster;
    private readonly List<string> lookups = [];
    private readonly string exporter = new TelemetryExporterOptions().Namespace;
    private Func<string, IPAddress[]> addresses = _ => [IPAddress.Parse("8.8.8.8")];
    private bool enabled = true;

    public TelemetryDeliveryReaderTests()
    {
        cluster = new FakeKubernetesApi(clock).AddNamespace(Collector);
        SeedChart();
    }

    // The texts are those of the pinned image, which TelemetryExporterImageTests compares.
    [Theory]
    [InlineData(
        "Permanent error: rpc error: code = Unauthenticated desc = " + Http + "401, Message=",
        "CredentialsRejected")]
    [InlineData("rpc error: code = PermissionDenied desc = " + Http + "403, Message=", "CredentialsRejected")]
    [InlineData("Throttle (2s), error: rpc error: code = ResourceExhausted desc = " + Http + "429", "RateLimited")]
    [InlineData("rpc error: code = Unavailable desc = " + Http + "503, Message=", "DestinationError")]
    [InlineData("rpc error: code = Unknown desc = " + Http + "500, Message=x509: no", "DestinationError")]
    [InlineData("rpc error: code = Unimplemented desc = " + Http + "404, Message=", "RequestRefused")]
    [InlineData("rpc error: code = Unknown desc = " + Http + "413, Message=", "RequestRefused")]
    [InlineData("rpc error: code = Unauthenticated desc = no", "CredentialsRejected")]
    [InlineData("rpc error: code = PermissionDenied desc = no", "CredentialsRejected")]
    [InlineData("rpc error: code = ResourceExhausted desc = slow down", "RateLimited")]
    [InlineData("rpc error: code = Unavailable desc = maintenance", "DestinationError")]
    [InlineData("rpc error: code = Internal desc = oops", "DestinationError")]
    [InlineData("rpc error: code = Unimplemented desc = unknown service", "RequestRefused")]
    [InlineData("rpc error: code = DeadlineExceeded desc = context deadline exceeded", "NoAnswer")]
    [InlineData(
        "rpc error: code = Unavailable desc = connection error: desc = \"transport: Error while dialing: dial tcp 1.2.3.4:4317: connect: connection refused\"",
        "NoAnswer")]
    [InlineData(
        "rpc error: code = Unavailable desc = connection error: desc = \"transport: authentication handshake failed: tls: failed to verify certificate: x509: certificate signed by unknown authority\"",
        "CertificateNotTrusted")]
    [InlineData(
        "rpc error: code = Unavailable desc = connection error: desc = \"error reading server preface: http2: frame too large\"",
        "RequestRefused")]
    [InlineData(
        "failed to make an HTTP request: Post \"https://a.example/v1/logs\": tls: failed to verify certificate: x509: certificate has expired",
        "CertificateNotTrusted")]
    [InlineData(
        "failed to make an HTTP request: Post \"https://a.example/v1/logs\": http: server gave HTTP response to HTTPS client",
        "RequestRefused")]
    [InlineData(
        "failed to make an HTTP request: Post \"https://a.example/v1/logs\": dial tcp: lookup a.example: no such host",
        "NoAnswer")]
    [InlineData("context deadline exceeded", "NoAnswer")]
    [InlineData("something new", "Unknown")]
    [InlineData("sending queue is full", null)]
    public void The_reason_comes_from_the_error(string error, string? reason) => Assert.Equal(
        reason,
        TelemetryDeliveryLog.Classify(error)?.ToString());

    [Fact]
    public void The_log_tells_deliveries_retries_and_losses_apart()
    {
        var log = new TelemetryDeliveryLog();
        foreach (var line in (string[])
                 [
                     $"otelcol_exporter_sent_log_records{{exporter=otlp_http/{Id(1)}}} 15",
                     $"otelcol_exporter_sent_metric_points{{exporter=otlp_grpc/{Id(1)}}} 3",
                     $"otelcol_exporter_send_failed_spans{{exporter=otlp_grpc/{Id(1)}}} 3",
                     $"otelcol_exporter_enqueue_failed_log_records{{exporter=otlp_http/{Id(2)}}} 3",
                     Message(Retry, 3, "logs", "context deadline exceeded"),
                     Message("Exporting failed. Rejecting data.", 3, "logs", "sending queue is full"),
                     Message("Partial success response", 4, "traces", null),
                     // A warning, and nothing was refused.
                     Message("Partial success response", 5, "logs", null, 0),
                     Message("Partial success response", 6, "logs", null, 2),
                     // Not lost: the queue is on the volume.
                     Message(Drop, 5, "logs", "interrupted due to shutdown: context deadline exceeded"),
                     Message("Initializing new persistent queue", 5, "logs", null),
                     // What somebody else could write, and what is cut off.
                     $"evil otelcol_exporter_sent_log_records{{exporter=otlp_http/{Id(5)}}} 15",
                     Message(Drop, 5, "logs", "rpc error: code = Unauthenticated desc = no")[..^9],
                     $"otelcol_exporter_sent_log_records{{exporter=otlp_http/{Id(5)}}} 15\"}}",
                     Message(Drop, 5, "logs", "x").Replace(Id(5), "nop", StringComparison.Ordinal),
                     "otelcol_exporter_sent_log_records{exporter=otlp_http/x} 15", "\t\t\t\t", "",
                 ])
            log.Read(line);

        Assert.Equal(
            new TelemetrySignalObservation(true, false, false, null),
            log.Find(Id(1), TelemetrySignalKind.Logs));
        Assert.Equal(
            new TelemetrySignalObservation(true, false, false, null),
            log.Find(Id(1), TelemetrySignalKind.Metrics));
        Assert.Equal(
            new TelemetrySignalObservation(false, true, false, null),
            log.Find(Id(1), TelemetrySignalKind.Traces));
        Assert.Equal(
            new TelemetrySignalObservation(false, true, false, null),
            log.Find(Id(2), TelemetrySignalKind.Logs));
        Assert.Equal(
            new TelemetrySignalObservation(false, true, true, TelemetryDeliveryFailure.NoAnswer),
            log.Find(Id(3), TelemetrySignalKind.Logs));
        Assert.Equal(
            new TelemetrySignalObservation(false, true, false, TelemetryDeliveryFailure.RequestRefused),
            log.Find(Id(4), TelemetrySignalKind.Traces));
        Assert.Equal(
            new TelemetrySignalObservation(false, true, false, TelemetryDeliveryFailure.RequestRefused),
            log.Find(Id(6), TelemetrySignalKind.Logs));
        Assert.Null(log.Find(Id(5), TelemetrySignalKind.Logs));
    }

    [Fact]
    public async Task A_check_reads_the_pods_of_the_current_revision_and_every_line_once()
    {
        await SeedExporterAsync(
            state => state with
            {
                Rejected = state.Rejected.Add(Id(2), TelemetryDestinationProblem.HeaderValue),
                Denied = state.Denied.Add(Id(3)),
            },
            Id(1));
        SeedPod(exporter, "new-0", "new", $"otelcol_exporter_sent_log_records{{exporter=otlp_http/{Id(1)}}} 1");
        SeedPod(exporter, "old-1", "old", Message(Drop, 1, "logs", "rpc error: code = Unauthenticated desc = no"));
        SeedPod(
            Collector,
            "receiver-1",
            "",
            $"vpole.missing_header.logs{{vpole.tenant.id={Id(7)},vpole.resource.id={Id(8)}}} 40",
            "vpole.other_header.traces{} 2",
            "vpole.missing_header.metrics{vpole.tenant.id=evil,vpole.resource.id=evil} 40",
            "metric.count{} 5");

        var first = Assert.IsType<TelemetryDeliveryObservation>(await ReadAsync());
        Assert.Equal(
            new RunningTelemetryDestination(1, new TelemetrySignalObservation(true, false, false, null), null, null),
            first.Destinations[Id(1)]);
        Assert.Equal(
            new StoppedTelemetryDestination(TelemetryDeliveryFailure.SettingsUnusable),
            first.Destinations[Id(2)]);
        Assert.Equal(
            new StoppedTelemetryDestination(TelemetryDeliveryFailure.SecretNotReadable),
            first.Destinations[Id(3)]);
        Assert.Equal(3, first.Destinations.Count);
        var now = clock.GetUtcNow().UtcDateTime;
        Assert.Equal(
            [
                new DroppedTelemetry(new TelemetrySender(Id(7), Id(8)), TelemetrySignalKind.Logs, 40, now),
                new DroppedTelemetry(null, TelemetrySignalKind.Traces, 2, now),
            ],
            first.Dropped.AsEnumerable());
        Assert.Equal(2, first.ReadUntil.Count);

        clock.Advance(TimeSpan.FromSeconds(30));
        var second = Assert.IsType<TelemetryDeliveryObservation>(await ReadAsync(first.ReadUntil));
        Assert.Equal(
            new RunningTelemetryDestination(1, new TelemetrySignalObservation(false, false, false, null), null, null),
            second.Destinations[Id(1)]);
        Assert.Empty(second.Dropped);
        Assert.Equal(first.ReadUntil, second.ReadUntil);
    }

    [Fact]
    public async Task A_line_from_the_future_hides_no_later_one()
    {
        await SeedExporterAsync(state => state, Id(1));
        SeedPod(exporter, "new-0", "new", $"otelcol_exporter_sent_log_records{{exporter=otlp_http/{Id(1)}}} 1");
        cluster.Modify<V1Pod>(
            exporter,
            "new-0",
            pod => pod.Status.StartTime = new DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc));

        var observation = Assert.IsType<TelemetryDeliveryObservation>(await ReadAsync());

        Assert.False(((RunningTelemetryDestination)observation.Destinations[Id(1)]).Logs!.Delivered);
        Assert.True(Assert.Single(observation.ReadUntil).Value <= clock.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task A_long_line_is_cut_and_the_next_one_is_complete()
    {
        var text = $"first\n\n{new string('x', TelemetryDeliveryReader.LongestLine + 50_000)}\nlast";

        var lines = new List<string>();
        await foreach (var line in TelemetryDeliveryReader.ReadLinesAsync(new StringReader(text), default))
            lines.Add(line);

        Assert.Equal(["first", "", new string('x', TelemetryDeliveryReader.LongestLine), "last"], lines);
    }

    [Fact]
    public async Task Without_an_answer_there_is_no_observation()
    {
        await SeedExporterAsync(state => state, Id(1));
        Assert.Null(await ReadAsync());
        SeedPod(exporter, "new-0", "new", "");
        Assert.NotNull(await ReadAsync());

        cluster.Fail(request => request.Path.EndsWith("/log", StringComparison.Ordinal), HttpStatusCode.Forbidden);
        Assert.Null(await ReadAsync());
    }

    [Fact]
    public async Task An_exporter_that_is_not_there_or_stopped_is_known_and_a_rollout_is_not_that()
    {
        Assert.IsType<TelemetryExporterStopped>(await ReadAsync());
        await SeedExporterAsync(state => state, Id(1));
        SeedPod(exporter, "new-0", "new", "");
        Assert.IsType<TelemetryDeliveryObservation>(await ReadAsync());

        // Every pod is replaced or does not start.
        cluster.Delete<V1Pod>(exporter, "new-0");
        Assert.Null(await ReadAsync());

        cluster.Modify<V1StatefulSet>(exporter, TelemetryExporterManifest.Name, item => item.Spec.Replicas = 0);
        Assert.IsType<TelemetryExporterStopped>(await ReadAsync());
        cluster.Modify<V1StatefulSet>(exporter, TelemetryExporterManifest.Name, item => item.Spec.Replicas = 2);
        Assert.Null(await ReadAsync());
        enabled = false;
        Assert.IsType<TelemetryExporterStopped>(await ReadAsync());
    }

    /// <summary>Without the right to the log, an exporter that was stopped must not count as stopped for good.</summary>
    [Fact]
    public async Task A_log_that_cannot_be_read_belongs_to_a_running_exporter_only_when_a_pod_is_ready()
    {
        await SeedExporterAsync(state => state, Id(1));
        SeedPod(exporter, "new-0", "new", "");
        cluster.Fail(
            request => request.Path.EndsWith("/log", StringComparison.Ordinal),
            HttpStatusCode.Forbidden,
            times: 2);

        Assert.Null(await ReadAsync());
        cluster.Modify<V1StatefulSet>(exporter, TelemetryExporterManifest.Name, item => item.Status.ReadyReplicas = 1);
        Assert.IsType<TelemetryExporterUnreadable>(await ReadAsync());
    }

    /// <summary>A new problem needs a decision: can the tenant correct it, or only an administrator?</summary>
    [Fact]
    public void Every_problem_of_a_destination_that_is_left_out_has_a_reason()
    {
        var reasons = new Dictionary<TelemetryDestinationProblem, TelemetryDeliveryFailure>
        {
            [TelemetryDestinationProblem.HeaderValue] = TelemetryDeliveryFailure.SettingsUnusable,
            [TelemetryDestinationProblem.HeadersTooLarge] = TelemetryDeliveryFailure.SettingsUnusable,
            [TelemetryDestinationProblem.CertificateAuthority] = TelemetryDeliveryFailure.SettingsUnusable,
            [TelemetryDestinationProblem.StopsExporter] = TelemetryDeliveryFailure.SettingsUnusable,
            [TelemetryDestinationProblem.CredentialsUnavailable] = TelemetryDeliveryFailure.CollectorUnavailable,
            [TelemetryDestinationProblem.NoCapacity] = TelemetryDeliveryFailure.CollectorUnavailable,
        };

        Assert.All(
            Enum.GetValues<TelemetryDestinationProblem>(),
            problem => Assert.Equal(reasons[problem], TelemetryDeliveryReader.Explain(problem)));
    }

    [Theory]
    [InlineData("10.1.2.3", "AddressNotAllowed")]
    [InlineData("::ffff:10.1.2.3", "AddressNotAllowed")]
    [InlineData("fd00::1", "AddressNotAllowed")]
    [InlineData("10.1.2.3 8.8.8.8", "NoAnswer")]
    [InlineData("10.9.0.1", "NoAnswer")]
    [InlineData("", "NoAnswer")]
    public async Task A_closed_address_explains_why_nobody_answers(string resolved, string reason)
    {
        await SeedExporterAsync(state => state, Id(1), Id(2));
        SeedPod(
            exporter,
            "new-0",
            "new",
            Message(Retry, 1, "logs", "context deadline exceeded"),
            Message(Drop, 2, "logs", "rpc error: code = Unauthenticated desc = no"));
        addresses = _ => [.. resolved.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(IPAddress.Parse)];

        var observation = Assert.IsType<TelemetryDeliveryObservation>(await ReadAsync());

        Assert.Equal(reason, Failure(1));
        Assert.Equal("CredentialsRejected", Failure(2));
        Assert.Equal(["otlp1.example.com"], lookups);

        string? Failure(int id) =>
            ((RunningTelemetryDestination)observation.Destinations[Id(id)]).Logs!.Failure?.ToString();
    }

    private async Task<TelemetryExporterObservation?> ReadAsync(IReadOnlyDictionary<string, DateTime>? readUntil = null)
    {
        using var client = cluster.CreateClient();
        return await new TelemetryDeliveryReader(
            _ => Task.FromResult<LookupDefaultDeploymentTargetOutcome>(Target()),
            new FixedKubernetesClientProvider(client),
            Options.Create(new TelemetryExporterOptions()),
            (host, _) =>
            {
                lookups.Add(host);
                return Task.FromResult(addresses(host));
            },
            clock,
            NullLogger<TelemetryDeliveryReader>.Instance).ReadAsync(
            new TelemetryDeliveryCheck(readUntil ?? ImmutableDictionary<string, DateTime>.Empty),
            default);
    }

    /// <summary>The first revision, with logs for each destination.</summary>
    private async Task SeedExporterAsync(
        Func<TelemetryExporterState, TelemetryExporterState> change,
        params string[] destinations)
    {
        var settings = new TelemetryExporterOptions().ToSettings();
        var configuration = TelemetryExporterConfiguration.Create(
            destinations.Select((id, index) => new TelemetryExporterDestination(
                id,
                new ExternalTelemetryConnection(
                    $"https://otlp{index + 1}.example.com",
                    TelemetryDestinationProtocol.HttpProtobuf,
                    TelemetryDestinationTlsMode.SystemTrust,
                    []),
                new TelemetryDestinationCredentials(1, ImmutableDictionary<string, string>.Empty, null),
                new TelemetryExporterResources([Id(10_000 + index)], [], []))),
            [],
            10L << 30,
            TelemetryExporterHistory.None);
        using var client = cluster.CreateClient();
        var exporterCluster = new TelemetryExporterCluster(client, settings);
        await exporterCluster.EnsureNamespaceAsync(default);
        await exporterCluster.CreateConfigurationAsync(
            TelemetryExporterManifest.BuildConfiguration(settings, 1, configuration),
            default);
        await exporterCluster.WriteStatefulSetAsync(
            TelemetryExporterManifest.BuildStatefulSet(settings, 1, configuration),
            null,
            default);
        cluster.Modify<V1StatefulSet>(
            exporter,
            TelemetryExporterManifest.Name,
            item => item.Status = new V1StatefulSetStatus { Replicas = 2, UpdateRevision = "new" });
        await exporterCluster.WriteStateAsync(
            await exporterCluster.ReadStateAsync(default),
            change(
                TelemetryExporterState.Initial.Start(
                    "content",
                    configuration.Entries.ToImmutableSortedDictionary(
                        entry => entry.Key,
                        entry => new AppliedTelemetryDestination(
                            1,
                            entry.Value.Fingerprint(),
                            new TelemetryDestinationSignals(true, false, false))),
                    clock.GetUtcNow())),
            default);
    }

    private void SeedPod(
        string namespaceName,
        string name,
        string revision,
        params string[] lines)
    {
        cluster.Seed(
            new V1Pod
            {
                Metadata = new V1ObjectMeta
                {
                    Name = name,
                    NamespaceProperty = namespaceName,
                    Labels = new Dictionary<string, string>(
                        namespaceName == Collector ? ReceiverLabels : TelemetryExporterManifest.Labels)
                    {
                        ["controller-revision-hash"] = revision,
                    },
                },
                Spec = new V1PodSpec { Containers = [new V1Container { Name = "collector" }] },
                Status = new V1PodStatus
                {
                    StartTime = clock.GetUtcNow().UtcDateTime,
                    ContainerStatuses =
                    [
                        new V1ContainerStatus
                        {
                            Name = "collector",
                            Image = "",
                            ImageID = "",
                            State = new V1ContainerState { Running = new V1ContainerStateRunning() },
                        },
                    ],
                },
            });
        cluster.SetPodLog(namespaceName, name, string.Join('\n', lines));
    }

    private static Dictionary<string, string> ReceiverLabels { get; } = new()
        { ["app.kubernetes.io/name"] = "vpole-telemetry", ["app.kubernetes.io/component"] = "receiver" };

    private void SeedChart()
    {
        cluster.Seed(
            new V1DaemonSet
            {
                Metadata = new V1ObjectMeta
                {
                    Name = "agent",
                    NamespaceProperty = Collector,
                    Labels = new Dictionary<string, string> { ["app.kubernetes.io/name"] = "vpole-telemetry" },
                },
                Spec = new V1DaemonSetSpec(),
            });
        cluster.Seed(
            new V1Deployment
            {
                Metadata = new V1ObjectMeta
                {
                    Name = "receiver", NamespaceProperty = Collector, Labels = ReceiverLabels,
                },
                Spec = new V1DeploymentSpec { Selector = new V1LabelSelector { MatchLabels = ReceiverLabels } },
            });
    }

    private DeploymentTargetLookupDto Target() => new(
        Id(3_000),
        "Cluster",
        "cluster",
        "InCluster",
        1,
        new DeploymentTargetWorkloadConfigurationLookupDto(
            1,
            null,
            new DeploymentTargetNetworkSourcesDto(
                ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty.Add(
                    TelemetryExporterReconciler.CollectorSourceName,
                    new DeploymentTargetPodNetworkSourceDto(Collector, ImmutableDictionary<string, string>.Empty))),
            new DeploymentTargetNetworkDestinationsDto(
                ImmutableDictionary<string, DeploymentTargetNetworkDestinationDto>.Empty.Add(
                    TelemetryExporterNetworkPolicy.AllowedDestinationPrefix + "lab",
                    new DeploymentTargetCidrNetworkDestinationDto(["10.9.0.0/16"], [443])))),
        1,
        enabled,
        true,
        false,
        "Healthy",
        "cluster",
        DeploymentTargetNetworkPolicyDto.Unknown);

    private static string Message(
        string message,
        int destination,
        string signal,
        string? error,
        long? refused = null) => "2026-12-28T10:00:00.000Z\terror\tinternal/queue_sender.go:57\t" + message + "\t" +
        JsonSerializer.Serialize(
            new Dictionary<string, object?>
            {
                ["otelcol.component.id"] = "otlp_http/" + Id(destination),
                ["otelcol.signal"] = signal,
                ["error"] = error,
                ["dropped_log_records"] = refused,
            });

    private static string Id(int value) => value.ToString("x24", CultureInfo.InvariantCulture);

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan duration) => now += duration;
    }
}
