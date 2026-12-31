// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Features.Telemetry.Runtime;
using Pole.Testing;
using Xunit;

namespace Pole.Features.Telemetry.Tests.Integration;

/// <summary>
///     Runs the pinned collector image with a generated configuration. The exporter serves all tenants, so a setting that
///     vPole accepts must never stop it.
/// </summary>
public sealed class TelemetryExporterImageTests
{
    private const string Key = "${file:/etc/vpole-telemetry/tls/tls.key}";

    private const string ConfigurationDirectory = "/etc/vpole-telemetry/config";

    // Every address here passes the rules for a destination.
    private static readonly string[] HttpEndpoints =
    [
        "https://otlp.example.com", "https://otlp.example.com/", "https://otlp.example.com:8443/base/path/",
        "https://otlp.example.com/$HOME/$$/a$", "https://otlp.example.com/%7Bx%7D/%25", "https://192.0.2.1/v1",
        "https://[2001:db8::1]:4318/x", "HTTPS://OTLP.EXAMPLE.COM/A;b=c/@:!'()*,&=+", "https://under_score.example.com",
        "https://otlp.example.com.", "https://otlp.example.com:0/x", "https://xn--e1afmkfd.example/",
    ];

    private static readonly string[] GrpcEndpoints =
    [
        "https://otlp.example.com", "https://otlp.example.com:4317", "https://[2001:db8::1]", "https://192.0.2.1:4317/",
        "https://under_score.example.com", "HTTPS://OTLP.EXAMPLE.COM", "https://otlp.example.com.",
    ];

    [Fact]
    public async Task The_collector_starts_with_every_accepted_setting_and_expands_none()
    {
        var configuration = TelemetryExporterConfiguration.Create(
            Destinations(),
            [],
            10L << 30,
            TelemetryExporterHistory.None);
        Assert.Empty(configuration.Rejected);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = Certificate(key, HashAlgorithmName.SHA256);

        await using var collector = Collector(configuration, key, certificate)
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilHttpRequestIsSucceeded(request => request.ForPort(TelemetryExporterConfiguration.HealthPort)
                        .ForStatusCode(HttpStatusCode.OK)))
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        await collector.StartAsync(timeout.Token);

        var printed = await collector.ExecAsync(
            ["/otelcol-k8s", "print-config", "--mode=unredacted", .. Arguments(configuration)],
            timeout.Token);
        Assert.Equal(0, printed.ExitCode);
        Assert.Contains($"value: {Key}", printed.Stdout, StringComparison.Ordinal);
        Assert.Contains("endpoint: https://otlp.example.com/$HOME/$$/a$\n", printed.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", printed.Stdout, StringComparison.Ordinal);

        // The exporter believes the identity in the data, and a destination may point at the exporter itself.
        var port = collector.GetMappedPublicPort(TelemetryExporterConfiguration.OtlpPort);
        Assert.True(await AnswersAsync(collector.Hostname, port, certificate, timeout.Token));
        Assert.False(await AnswersAsync(collector.Hostname, port, null, timeout.Token));
    }

    /// <summary>
    ///     Kubernetes keeps the last 2048 bytes of the log. The names of other destinations are in them too, because the
    ///     collector reports what it has started and stopped.
    /// </summary>
    [Fact]
    public async Task The_last_lines_of_a_collector_that_does_not_start_name_the_destination()
    {
        var configuration = TelemetryExporterConfiguration.Create(
            Destinations(),
            [],
            10L << 30,
            TelemetryExporterHistory.None);
        var guilty = configuration.Entries
            .Keys
            .Order(StringComparer.Ordinal)
            .ElementAt(configuration.Entries.Count / 2);
        var file = JsonNode.Parse(configuration.Files["destinations-0.json"])!;
        var name = $"{configuration.Entries[guilty].Type}/{guilty}";
        file["exporters"]![name]!["tls"] = new JsonObject { ["ca_pem"] = "not a certificate" };
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = Certificate(key, HashAlgorithmName.SHA256);
        await using var collector = Collector(
                configuration with
                {
                    Files = new Dictionary<string, string>(configuration.Files)
                    {
                        ["destinations-0.json"] = file.ToJsonString(),
                    },
                },
                key,
                certificate)
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        await collector.StartAsync(timeout.Token);
        Assert.NotEqual(0, await collector.GetExitCodeAsync(timeout.Token));

        var (output, errors) = await collector.GetLogsAsync(timestampsEnabled: false, ct: timeout.Token);
        var log = output + errors;
        Assert.Equal([guilty], TelemetryExporterLog.DestinationIds(log[^Math.Min(log.Length, 2048)..]));
    }

    /// <summary>
    ///     vPole takes the state of a delivery from the log of the collector. A new version that writes another text must
    ///     fail here, and not hide a loss.
    /// </summary>
    [Fact]
    public async Task The_log_of_the_collector_says_what_was_delivered_and_why_not()
    {
        const int fullQueue = 7;
        (string Path, TelemetryDestinationProtocol Protocol, TelemetrySignalObservation Expected)[] cases =
        [
            ("http://127.0.0.1:9000/200", TelemetryDestinationProtocol.HttpProtobuf, new(true, false, false, null)),
            ("http://127.0.0.1:9000/partial", TelemetryDestinationProtocol.HttpProtobuf,
                new(true, true, false, TelemetryDeliveryFailure.RequestRefused)),
            ("http://127.0.0.1:9000/401", TelemetryDestinationProtocol.HttpProtobuf,
                new(false, true, false, TelemetryDeliveryFailure.CredentialsRejected)),
            ("http://127.0.0.1:9000/404", TelemetryDestinationProtocol.HttpProtobuf,
                new(false, true, false, TelemetryDeliveryFailure.RequestRefused)),
            ("http://127.0.0.1:9000/429", TelemetryDestinationProtocol.HttpProtobuf,
                new(false, false, true, TelemetryDeliveryFailure.RateLimited)),
            ("http://127.0.0.1:9000/503", TelemetryDestinationProtocol.HttpProtobuf,
                new(false, false, true, TelemetryDeliveryFailure.DestinationError)),
            ("http://127.0.0.1:9000/503", TelemetryDestinationProtocol.HttpProtobuf,
                new(false, true, true, TelemetryDeliveryFailure.DestinationError)),
            ("http://127.0.0.1:9", TelemetryDestinationProtocol.HttpProtobuf,
                new(false, false, true, TelemetryDeliveryFailure.NoAnswer)),
            ("http://no-such-host.invalid", TelemetryDestinationProtocol.HttpProtobuf,
                new(false, false, true, TelemetryDeliveryFailure.NoAnswer)),
            // Its health check speaks HTTP without TLS.
            ("https://127.0.0.1:13133", TelemetryDestinationProtocol.HttpProtobuf,
                new(false, false, true, TelemetryDeliveryFailure.RequestRefused)),
            // The exporter itself: nobody trusts its certificate.
            ("https://127.0.0.1:4317", TelemetryDestinationProtocol.HttpProtobuf,
                new(false, false, true, TelemetryDeliveryFailure.CertificateNotTrusted)),
            ("https://127.0.0.1:4317", TelemetryDestinationProtocol.Grpc,
                new(false, false, true, TelemetryDeliveryFailure.CertificateNotTrusted)),
            ("http://127.0.0.1:9", TelemetryDestinationProtocol.Grpc,
                new(false, false, true, TelemetryDeliveryFailure.NoAnswer)),
            // The same message in the log, but nothing was refused.
            ("http://127.0.0.1:9000/warning", TelemetryDestinationProtocol.HttpProtobuf, new(true, false, false, null)),
        ];
        var configuration = TelemetryExporterConfiguration.Create(
            cases.Select((item, index) => new TelemetryExporterDestination(
                Id(index + 1),
                new ExternalTelemetryConnection(
                    item.Path,
                    item.Protocol,
                    item.Path.StartsWith("https", StringComparison.Ordinal)
                        ? TelemetryDestinationTlsMode.SystemTrust
                        : TelemetryDestinationTlsMode.Insecure,
                    []),
                new TelemetryDestinationCredentials(1, ImmutableDictionary<string, string>.Empty, null),
                new TelemetryExporterResources([Id(1_001 + index)], [], []))),
            [],
            10L << 30,
            TelemetryExporterHistory.None);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = Certificate(key, HashAlgorithmName.SHA256);
        // The test sends without a certificate, and one queue takes only a few records.
        var test = $$"""
                     {
                       "receivers": { "otlp": { "protocols": { "http": { "endpoint": "0.0.0.0:4318" } } } },
                       "exporters": { "otlp_http/{{Id(fullQueue)}}": { "sending_queue": {
                         "queue_size": 400, "batch": { "min_size": 100, "max_size": 200 } } } }
                     }
                     """;
        await using var collector = Collector(
                configuration with
                {
                    Files = new Dictionary<string, string>(configuration.Files) { ["test.json"] = test },
                },
                key,
                certificate)
            .WithPortBinding(4318, true)
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilHttpRequestIsSucceeded(request => request.ForPort(TelemetryExporterConfiguration.HealthPort)
                        .ForStatusCode(HttpStatusCode.OK)))
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        await collector.StartAsync(ct);
        await using var destination = new ContainerBuilder(TelemetryExporterSettings.DefaultCleanupImage)
            .WithTestOwnership(TestRunIdentity.Create())
            .WithCreateParameterModifier(parameters => parameters.HostConfig!.NetworkMode = $"container:{collector.Id}")
            .WithResourceMapping(Encoding.ASCII.GetBytes(Answer), FilePath.Of("/answer.sh"))
            .WithCommand("nc", "-lk", "-p", "9000", "-e", "sh", "/answer.sh")
            .Build();
        await destination.StartAsync(ct);

        using var client = new HttpClient();
        client.BaseAddress = new Uri($"http://{collector.Hostname}:{collector.GetMappedPublicPort(4318)}");
        // The counts come every 15 seconds, and a queue has to fill up.
        var expected = cases.Select((item, index) => (index, item.Path, (TelemetrySignalObservation?)item.Expected))
            .ToArray();
        var seen = expected;
        for (var attempt = 0; attempt < 60; attempt++)
        {
            for (var index = 0; index < cases.Length; index++)
            {
                using var response = await client.PostAsync(
                    "/v1/logs",
                    new StringContent(Log(Id(1_001 + index)), Encoding.UTF8, "application/json"),
                    ct);
                response.EnsureSuccessStatusCode();
            }

            await Task.Delay(1_000, ct);
            var log = (await ReadAsync()).Log;
            seen =
            [
                .. cases.Select((item, index) => (index, item.Path, log.Find(Id(index + 1), TelemetrySignalKind.Logs))),
            ];
            if (seen.SequenceEqual(expected))
                break;
        }

        Assert.Equal(expected, seen);
        // A normal end is no error, and the requests that still wait are not lost.
        await destination.StopAsync(ct);
        await collector.StopAsync(ct);
        Assert.Equal(0, await collector.GetExitCodeAsync(ct));
        var ended = await ReadAsync();
        Assert.Contains("interrupted due to shutdown", ended.Text, StringComparison.Ordinal);
        Assert.False(ended.Log.Find(Id(6), TelemetrySignalKind.Logs)!.Lost);
        return;

        async Task<(string Text, TelemetryDeliveryLog Log)> ReadAsync()
        {
            var (output, errors) = await collector.GetLogsAsync(timestampsEnabled: false, ct: ct);
            var log = new TelemetryDeliveryLog();
            foreach (var line in (output + errors).Split('\n'))
                log.Read(line);
            return (output + errors, log);
        }

        static string Log(string resource) => $$$"""
                                                 {"resourceLogs":[{"resource":{"attributes":[{"key":"vpole.resource.id","value":{"stringValue":"{{{resource}}}"}}]},
                                                 "scopeLogs":[{"logRecords":[{"body":{"stringValue":"text"}}]}]}]}
                                                 """;
    }

    /// <summary>
    ///     A service that the exporter does not know yet sends to the default of its group, and nothing else does: no service
    ///     with a choice of its own, no other group and no other tenant.
    /// </summary>
    [Fact]
    public async Task The_default_of_a_group_gets_the_first_data_of_a_new_service_and_of_nobody_else()
    {
        const int byDefault = 1, chosen = 2, leftOut = 3;
        const int tenant = 10, group = 20, known = 101, silent = 102, unusable = 103;
        var configuration = TelemetryExporterConfiguration.Create(
            [
                To(byDefault) with { Groups = new TelemetryExporterGroups(Id(tenant), [Id(group)], [], [], []) },
                To(chosen, known),
                To(leftOut, unusable) with
                {
                    Credentials = new TelemetryDestinationCredentials(
                        1,
                        ImmutableDictionary<string, string>.Empty.Add("x", "line\n"),
                        null),
                },
            ],
            [Id(known), Id(silent), Id(unusable)],
            10L << 30,
            TelemetryExporterHistory.None);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = Certificate(key, HashAlgorithmName.SHA256);
        // The test sends without a certificate and reads what arrives.
        var plain = """{ "encoding": "json", "compression": "none" }""";
        var test = $$"""
                     {
                       "receivers": { "otlp": { "protocols": { "http": { "endpoint": "0.0.0.0:4318" } } } },
                       "exporters": { "otlp_http/{{Id(byDefault)}}": {{plain}}, "otlp_http/{{Id(chosen)}}": {{plain}} }
                     }
                     """;
        await using var collector = Collector(
                configuration with
                {
                    Files = new Dictionary<string, string>(configuration.Files) { ["test.json"] = test },
                },
                key,
                certificate)
            .WithPortBinding(4318, true)
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilHttpRequestIsSucceeded(request => request.ForPort(TelemetryExporterConfiguration.HealthPort)
                        .ForStatusCode(HttpStatusCode.OK)))
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        await collector.StartAsync(ct);
        await using var destination = new ContainerBuilder(TelemetryExporterSettings.DefaultCleanupImage)
            .WithTestOwnership(TestRunIdentity.Create())
            .WithCreateParameterModifier(parameters => parameters.HostConfig!.NetworkMode = $"container:{collector.Id}")
            .WithTmpfsMount("/received")
            .WithResourceMapping(Encoding.ASCII.GetBytes(Keep), FilePath.Of("/keep.sh"))
            .WithCommand("nc", "-lk", "-p", "9000", "-e", "sh", "/keep.sh")
            .Build();
        await destination.StartAsync(ct);
        using var client = new HttpClient();
        client.BaseAddress = new Uri($"http://{collector.Hostname}:{collector.GetMappedPublicPort(4318)}");

        // One request, as the agent sends the data of a whole node.
        await SendAsync(
            Resource("new", tenant, group, 201),
            Resource("known", tenant, group, known),
            Resource("silent", tenant, group, silent),
            Resource("unusable", tenant, group, unusable),
            Resource("other-group", tenant, 21, 202),
            Resource("other-tenant", 11, group, 203),
            Resource("no-group", tenant, null, 204));
        await ReceivedAsync(["new"], ["known"]);
        // What comes later proves that nothing else is still on its way.
        await SendAsync(Resource("new-end", tenant, group, 201), Resource("known-end", tenant, group, known));
        await ReceivedAsync(["new", "new-end"], ["known", "known-end"]);
        return;

        static TelemetryExporterDestination To(int id, params int[] resources) => new(
            Id(id),
            new ExternalTelemetryConnection(
                $"http://127.0.0.1:9000/{id}",
                TelemetryDestinationProtocol.HttpProtobuf,
                TelemetryDestinationTlsMode.Insecure,
                []),
            new TelemetryDestinationCredentials(1, ImmutableDictionary<string, string>.Empty, null),
            new TelemetryExporterResources([.. resources.Select(Id)], [], []));

        static JsonObject Resource(
            string text,
            int tenantId,
            int? groupId,
            int resourceId)
        {
            var attributes = new JsonArray();
            foreach (var (name, id) in new[]
                     {
                         ("vpole.tenant.id", (int?)tenantId), ("vpole.resource_group.id", groupId),
                         ("vpole.resource.id", resourceId),
                     })
                if (id is { } value)
                    attributes.Add(
                        (JsonNode)new JsonObject
                        {
                            ["key"] = name,
                            ["value"] = new JsonObject { ["stringValue"] = Id(value) },
                        });
            return new JsonObject
            {
                ["resource"] = new JsonObject { ["attributes"] = attributes },
                ["scopeLogs"] = new JsonArray(
                    new JsonObject
                    {
                        ["logRecords"] = new JsonArray(
                            new JsonObject { ["body"] = new JsonObject { ["stringValue"] = $"<{text}>" } }),
                    }),
            };
        }

        async Task SendAsync(params JsonObject[] resources)
        {
            var body = new JsonObject { ["resourceLogs"] = new JsonArray([.. resources]) }.ToJsonString(
                new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            using var response = await client.PostAsync(
                "/v1/logs",
                new StringContent(body, Encoding.UTF8, "application/json"),
                ct);
            response.EnsureSuccessStatusCode();
        }

        async Task ReceivedAsync(string[] ofDefault, string[] ofChosen)
        {
            string[] expected =
            [
                .. ofDefault.Select(text => $"{byDefault} {text}"), .. ofChosen.Select(text => $"{chosen} {text}"),
            ];
            string[] seen = [];
            for (var attempt = 0;
                 attempt < 60 && !seen.SequenceEqual(expected.Order(StringComparer.Ordinal));
                 attempt++)
            {
                await Task.Delay(500, ct);
                List<string> read = [];
                foreach (var id in (int[])[byDefault, chosen, leftOut])
                    read.AddRange(await ReadAsync(id));
                seen = [.. read.Order(StringComparer.Ordinal)];
            }

            Assert.Equal(expected.Order(StringComparer.Ordinal), seen);
        }

        async Task<IEnumerable<string>> ReadAsync(int id)
        {
            var read = await destination.ExecAsync(["sh", "-c", $"cat /received/{id} 2>/dev/null || true"], ct);
            return Regex.Matches(read.Stdout, "<([a-z-]+)>").Select(match => $"{id} {match.Groups[1].Value}");
        }
    }

    /// <summary>Accepts everything and writes it to a file with the name of the first part of the path.</summary>
    private const string Keep = """
                                read -r method path version
                                length=0
                                while read -r name value; do
                                  value=$(printf %s "$value" | tr -d '\r')
                                  case "$name" in [Cc]ontent-[Ll]ength:) length=$value ;; esac
                                  [ "$(printf %s "$name" | tr -d '\r')" ] || break
                                done
                                path=${path#/}
                                head -c "$length" >> "/received/${path%%/*}"
                                printf 'HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}'
                                """;

    /// <summary>A destination whose answer is the first part of the path.</summary>
    private const string Answer = """
                                  read -r method path version
                                  length=0
                                  while read -r name value; do
                                    value=$(printf %s "$value" | tr -d '\r')
                                    case "$name" in [Cc]ontent-[Ll]ength:) length=$value ;; esac
                                    [ "$(printf %s "$name" | tr -d '\r')" ] || break
                                  done
                                  head -c "$length" > /dev/null
                                  path=${path#/}
                                  status=${path%%/*}
                                  type='Content-Type: application/x-protobuf'
                                  if [ "$status" = warning ]; then
                                    printf 'HTTP/1.1 200 OK\r\n%s\r\nContent-Length: 5\r\nConnection: close\r\n\r\n\012\003\022\001x' "$type"
                                  elif [ "$status" = partial ]; then
                                    printf 'HTTP/1.1 200 OK\r\n%s\r\nContent-Length: 4\r\nConnection: close\r\n\r\n\012\002\010\001' "$type"
                                  else
                                    printf 'HTTP/1.1 %s Answer\r\n%s\r\nContent-Length: 0\r\nConnection: close\r\n\r\n' "$status" "$type"
                                  fi
                                  """;

    private static string[] Arguments(TelemetryExporterConfiguration configuration) =>
    [
        .. configuration.Files.Keys.Order().Select(file => $"--config={ConfigurationDirectory}/{file}")
    ];

    private static ContainerBuilder Collector(
        TelemetryExporterConfiguration configuration,
        ECDsa key,
        X509Certificate2 certificate)
    {
        ContainerRuntimeBootstrap.ConfigureFromLabStateIfAvailable();
        var builder = new ContainerBuilder(TelemetryExporterSettings.DefaultImage)
            .WithTestOwnership(TestRunIdentity.Create())
            .WithEnvironment("POD_IP", "0.0.0.0")
            .WithTmpfsMount(TelemetryExporterConfiguration.StateDirectory)
            .WithPortBinding(TelemetryExporterConfiguration.HealthPort, true)
            .WithPortBinding(TelemetryExporterConfiguration.OtlpPort, true)
            .WithCommand(Arguments(configuration))
            .WithResourceMapping(
                Encoding.ASCII.GetBytes(certificate.ExportCertificatePem()),
                FilePath.Of(TelemetryExporterConfiguration.TlsDirectory + "/tls.crt"))
            .WithResourceMapping(
                Encoding.ASCII.GetBytes(certificate.ExportCertificatePem()),
                FilePath.Of(TelemetryExporterConfiguration.TlsDirectory + "/ca.crt"))
            .WithResourceMapping(
                Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()),
                FilePath.Of(TelemetryExporterConfiguration.TlsDirectory + "/tls.key"));
        foreach (var (file, content) in configuration.Files)
            builder = builder.WithResourceMapping(
                Encoding.UTF8.GetBytes(content),
                FilePath.Of($"{ConfigurationDirectory}/{file}"));
        return builder;
    }

    /// <summary>A gRPC server speaks first, as soon as it accepted the certificate of the client.</summary>
    private static async Task<bool> AnswersAsync(
        string host,
        int port,
        X509Certificate2? clientCertificate,
        CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, ct);
        await using var tls = new SslStream(client.GetStream());
        try
        {
            await tls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = "vpole-test",
                    ApplicationProtocols = [SslApplicationProtocol.Http2],
                    ClientCertificates = clientCertificate is null ? [] : [clientCertificate],
                    RemoteCertificateValidationCallback = (
                        _, _,
                        _, _) => true,
                },
                ct);
            return await tls.ReadAsync(new byte[1], ct) > 0;
        }
        catch (Exception exception) when (exception is IOException or AuthenticationException)
        {
            return false;
        }
    }

    [Fact]
    public async Task A_new_pod_deletes_only_the_queues_that_are_not_in_use()
    {
        var settings = new TelemetryExporterSettings(
            TelemetryExporterSettings.DefaultImage,
            TelemetryExporterSettings.DefaultCleanupImage,
            "telemetry-export",
            "standard",
            1);
        var configuration = TelemetryExporterConfiguration.Create(
            Destinations().Take(1),
            [],
            1L << 30,
            TelemetryExporterHistory.None);
        var list = TelemetryExporterManifest.BuildConfiguration(settings, 1, configuration)
            .Single(secret => secret.Data.ContainsKey("queues.txt"));
        var cleanup = TelemetryExporterManifest.BuildStatefulSet(settings, 1, configuration)
            .Spec
            .Template
            .Spec
            .InitContainers
            .Single(item => item.Name == "remove-unused-queues");
        ContainerRuntimeBootstrap.ConfigureFromLabStateIfAvailable();
        await using var container = new ContainerBuilder(cleanup.Image).WithTestOwnership(TestRunIdentity.Create())
            .WithTmpfsMount(TelemetryExporterConfiguration.StateDirectory)
            .WithResourceMapping(
                list.Data["queues.txt"],
                FilePath.Of(cleanup.VolumeMounts.Single(mount => mount.Name == "queue-list").MountPath + "/queues.txt"))
            .WithCommand("sleep", "120")
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await container.StartAsync(timeout.Token);
        string[] command = [.. cleanup.Command];

        // The first start of a pod finds an empty volume.
        Assert.Equal(0, (await container.ExecAsync(command, timeout.Token)).ExitCode);

        string[] kept = [.. configuration.Queues, "other"];
        string[] unused = [$"exporter_otlp_http_{Id(9_999)}_logs", configuration.Queues[0] + "2"];
        await container.ExecAsync(
            [
                "sh", "-c",
                $"cd {TelemetryExporterConfiguration.StateDirectory} && touch {string.Join(' ', kept.Concat(unused))}"
            ],
            timeout.Token);
        var cleaned = await container.ExecAsync(command, timeout.Token);
        Assert.True(cleaned.ExitCode == 0, cleaned.Stderr);
        var left = await container.ExecAsync(["ls", TelemetryExporterConfiguration.StateDirectory], timeout.Token);
        Assert.Equal(kept.Order(), left.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order());

        // Without the list, nothing may be deleted.
        await container.ExecAsync(["rm", "/etc/vpole-telemetry/queues/queues.txt"], timeout.Token);
        Assert.NotEqual(0, (await container.ExecAsync(command, timeout.Token)).ExitCode);
        left = await container.ExecAsync(["ls", TelemetryExporterConfiguration.StateDirectory], timeout.Token);
        Assert.Equal(kept.Length, left.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task The_chart_uses_the_same_collector_and_finds_the_exporter()
    {
        var values = await File.ReadAllTextAsync(
            Path.Combine(RepositoryPaths.FindRoot(), "infrastructure", "telemetry-collector", "values.yaml"));
        var image = TelemetryExporterSettings.DefaultImage.Split('@');
        var name = image[0].LastIndexOf(':');

        Assert.Contains($"repository: {image[0][..name]}\n", values, StringComparison.Ordinal);
        Assert.Contains($"tag: {image[0][(name + 1)..]}\n", values, StringComparison.Ordinal);
        Assert.Contains($"digest: {image[1]}\n", values, StringComparison.Ordinal);
        Assert.Contains($"port: {TelemetryExporterConfiguration.OtlpPort}\n", values, StringComparison.Ordinal);
        Assert.Contains(
            $"host: {TelemetryExporterManifest.ServerNames(new TelemetryExporterOptions().ToSettings())[0]}\n",
            values,
            StringComparison.Ordinal);
        foreach (var secret in (string[])
                 [TelemetryExporterReconciler.AgentTlsSecretName, TelemetryExporterReconciler.ReceiverTlsSecretName])
            Assert.Contains($"tlsSecretName: {secret}\n", values, StringComparison.Ordinal);

        var chart = await File.ReadAllTextAsync(
            Path.Combine(RepositoryPaths.FindRoot(), "infrastructure", "telemetry-collector", "Chart.yaml"));
        Assert.Contains($"\nversion: {TelemetryCollectorInspection.ChartVersion}\n", chart, StringComparison.Ordinal);
        var agent = await File.ReadAllTextAsync(
            Path.Combine(
                RepositoryPaths.FindRoot(),
                "infrastructure",
                "telemetry-collector",
                "templates",
                "agent.yaml"));
        Assert.Contains($"{TelemetryCollectorInspection.ChartVersionKey}: ", agent, StringComparison.Ordinal);
        Assert.Contains($"{TelemetryCollectorInspection.NamespacePrefixKey}: ", agent, StringComparison.Ordinal);
    }

    /// <summary>
    ///     A web service sends the logs of every container, because its container has no fixed name. The one that vPole adds
    ///     to its pods writes nothing for the user. This runs the part of the agent that reads the log files.
    /// </summary>
    [Fact]
    public async Task The_agent_reads_every_container_except_the_one_that_vPole_adds()
    {
        const string prefix = "test-pole";
        const string ofUser = "a line of the user";
        const string ofVPole = "a line of vPole";
        const string receiver = "  file_log:\n";
        const string next = "  kubelet_stats:\n";
        var template = await File.ReadAllTextAsync(
            Path.Combine(
                RepositoryPaths.FindRoot(),
                "infrastructure",
                "telemetry-collector",
                "templates",
                "agent-config.yaml"));
        var start = template.IndexOf(receiver, StringComparison.Ordinal);
        var files = template[start..template.IndexOf(next, start, StringComparison.Ordinal)]
            .Replace("{{ .Values.namespacePrefix }}", prefix, StringComparison.Ordinal)
            // The positions of the agent. This container starts once.
            .Replace("    storage: file_storage\n", "", StringComparison.Ordinal);
        Assert.DoesNotContain("{{", files, StringComparison.Ordinal);
        var configuration = $$"""
                              receivers:
                              {{files}}
                              exporters:
                                debug: { verbosity: detailed }
                              service:
                                telemetry: { metrics: { level: none } }
                                pipelines:
                                  logs: { receivers: [file_log], exporters: [debug] }
                              """;
        var pod = $"/var/log/pods/{prefix}-t-abcdefgh-is-{Id(1)}_shop-1_{Guid.NewGuid()}";
        ContainerRuntimeBootstrap.ConfigureFromLabStateIfAvailable();
        await using var agent = new ContainerBuilder(TelemetryExporterSettings.DefaultImage)
            .WithTestOwnership(TestRunIdentity.Create())
            .WithCreateParameterModifier(parameters => parameters.User = "0")
            .WithCommand("--config=/agent.yaml")
            .WithResourceMapping(Encoding.UTF8.GetBytes(configuration), FilePath.Of("/agent.yaml"))
            .WithResourceMapping(Line(ofVPole), FilePath.Of($"{pod}/{NetworkPolicyWait.WorkloadContainer}/0.log"))
            .WithResourceMapping(Line(ofUser), FilePath.Of($"{pod}/shop/0.log"))
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = timeout.Token;
        await agent.StartAsync(ct);

        while (!(await ReadAsync()).Contains(ofUser, StringComparison.Ordinal))
            await Task.Delay(200, ct);
        // The agent looks for files five times a second, so by now it has seen both.
        await Task.Delay(1_000, ct);
        Assert.DoesNotContain(ofVPole, await ReadAsync(), StringComparison.Ordinal);
        return;

        async Task<string> ReadAsync()
        {
            var (output, errors) = await agent.GetLogsAsync(timestampsEnabled: false, ct: ct);
            return output + errors;
        }

        static byte[] Line(string text) =>
            Encoding.UTF8.GetBytes($"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffffff}Z stdout F {text}\n");
    }

    private static IEnumerable<TelemetryExporterDestination> Destinations()
    {
        using var rsa = RSA.Create(2048);
        using var rsaAuthority = Certificate(rsa);
        using var curve = ECDsa.Create(ECCurve.NamedCurves.nistP521);
        using var curveAuthority = Certificate(curve, HashAlgorithmName.SHA512);
        var authority = $"{rsaAuthority.ExportCertificatePem()}\n{curveAuthority.ExportCertificatePem()}";
        var headers = new Dictionary<string, string>
        {
            ["authorization"] = Key,
            ["x-text"] = "\"'\\ {}[]#:%@`|>&*!?- ~",
            ["x-number"] = "0123",
            ["x-null"] = "null",
            ["x-empty"] = "",
            ["!#$%&'*+-.^_`|~"] = "$$ $HOME ${env:POD_IP}",
        };
        var id = 0;
        foreach (var (protocol, endpoints) in new[]
                 {
                     (TelemetryDestinationProtocol.HttpProtobuf, HttpEndpoints),
                     (TelemetryDestinationProtocol.Grpc, GrpcEndpoints),
                 })
        foreach (var endpoint in endpoints)
        foreach (var tls in Enum.GetValues<TelemetryDestinationTlsMode>())
        {
            var address = tls == TelemetryDestinationTlsMode.Insecure
                ? string.Concat("http", endpoint.AsSpan("https".Length))
                : endpoint;
            Assert.True(
                ExternalTelemetryRules.IsValidEndpoint(
                    address,
                    protocol == TelemetryDestinationProtocol.Grpc ? OtlpProtocol.Grpc : OtlpProtocol.HttpProtobuf),
                address);
            var values = tls == TelemetryDestinationTlsMode.Insecure ? [] : headers;
            ImmutableArray<string> resources = [Id(1_000 + id)];
            yield return new TelemetryExporterDestination(
                Id(++id),
                new ExternalTelemetryConnection(address, protocol, tls, [.. values.Keys]),
                new TelemetryDestinationCredentials(
                    1,
                    values.ToImmutableDictionary(),
                    tls == TelemetryDestinationTlsMode.CustomCa ? authority : null),
                new TelemetryExporterResources(resources, resources, []));
        }
    }

    private static X509Certificate2 Certificate(ECDsa key, HashAlgorithmName hash) =>
        SelfSign(new CertificateRequest("CN=vpole-test", key, hash));

    private static X509Certificate2 Certificate(RSA key) => SelfSign(
        new CertificateRequest("CN=vpole-test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

    private static X509Certificate2 SelfSign(CertificateRequest request)
    {
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static string Id(int value) => value.ToString("x24", CultureInfo.InvariantCulture);
}
