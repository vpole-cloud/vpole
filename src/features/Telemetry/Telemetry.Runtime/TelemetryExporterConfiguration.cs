// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.Telemetry.Runtime;

/// <summary>
///     The configuration of the exporter for all destinations of the installation. The collector merges the files. Each
///     one is stored in its own Secret, because a Kubernetes object holds at most 1 MiB. The same input gives the same
///     files in any order, so an unchanged state never replaces the exporter.
/// </summary>
/// <param name="Files">Content by file name. It contains credentials.</param>
/// <param name="Queues">Names of the queue files in use, so that others can be deleted.</param>
/// <param name="Rejected">Destinations that get no data, because their credentials cannot be used.</param>
public sealed record TelemetryExporterConfiguration(
    IReadOnlyDictionary<string, string> Files,
    IReadOnlyList<string> Queues,
    IReadOnlyList<RejectedTelemetryDestination> Rejected
)
{
    public const int OtlpPort = 4317;
    public const int HealthPort = 13133;
    public const string TlsDirectory = "/etc/vpole-telemetry/tls";
    public const string StateDirectory = "/var/lib/vpole-telemetry";

    /// <summary>Exporters are split over files of about this size. The signal files grow by about 50 bytes per resource.</summary>
    internal const int DestinationsFileCharacters = 512 * 1024;

    /// <summary>A queue has to take the largest request of a workload, which is 4 MiB, and more beside it.</summary>
    internal const int MinimumQueueBytes = 8 * 1024 * 1024;

    internal const int MaximumQueueBytes = 64 * 1024 * 1024;

    /// <summary>Destinations refuse requests that are too large, over gRPC those of more than 4 MiB by default.</summary>
    private const int MaximumRequestBytes = 1024 * 1024;

    private const string Logs = "logs";
    private const string Metrics = "metrics";
    private const string Traces = "traces";

    /// <param name="destinations">Destinations of all tenants. One without resources is left out.</param>
    /// <param name="storageBytes">Size of the volume that holds all queues.</param>
    public static TelemetryExporterConfiguration Create(
        IEnumerable<TelemetryExporterDestination> destinations,
        long storageBytes)
    {
        var rejected = new List<RejectedTelemetryDestination>();
        var accepted = new List<Exporter>();
        foreach (var destination in destinations.OrderBy(item => item.DestinationId, StringComparer.Ordinal))
        {
            var exporter = new Exporter(
                Id(destination.DestinationId),
                destination.Connection.Protocol == TelemetryDestinationProtocol.Grpc ? "otlp_grpc" : "otlp_http",
                new SortedDictionary<string, string[]>(StringComparer.Ordinal)
                {
                    [Logs] = Ids(destination.Resources.Logs),
                    [Metrics] = Ids(destination.Resources.Metrics),
                    [Traces] = Ids(destination.Resources.Traces),
                },
                new JsonObject());
            if (exporter.Resources.Values.All(resources => resources.Length == 0))
                continue;
            if (Fill(exporter.Settings, destination) is { } problem)
                rejected.Add(new RejectedTelemetryDestination(destination.DestinationId, problem));
            else
                accepted.Add(exporter);
        }

        string[] queues =
        [
            .. accepted.SelectMany(exporter =>
                exporter.Resources
                    .Where(signal => signal.Value.Length > 0)
                    .Select(signal => $"exporter_{exporter.Type}_{exporter.Id}_{signal.Key}")),
        ];
        // A full queue needs up to 2.3 times its size on disk, and its file never becomes smaller.
        var queueBytes = Math.Clamp(
            storageBytes / 3 / Math.Max(queues.Length, 1),
            MinimumQueueBytes,
            MaximumQueueBytes);
        var files = new Dictionary<string, string>(StringComparer.Ordinal) { ["base.json"] = Base().ToJsonString() };
        AddDestinations(files, accepted, queueBytes);
        foreach (var signal in (string[])[Logs, Metrics, Traces])
            files[$"{signal}.json"] = Signal(signal, accepted).ToJsonString();
        return new TelemetryExporterConfiguration(files, queues, rejected);
    }

    private static JsonObject Base() => Parse(
        $$"""
          {
            "extensions": {
              "health_check": { "endpoint": "${env:POD_IP}:{{HealthPort}}" },
              "file_storage": { "directory": "{{StateDirectory}}", "create_directory": false }
            },
            "receivers": {
              "otlp": { "protocols": { "grpc": { "endpoint": "${env:POD_IP}:{{OtlpPort}}", "tls": {
                "cert_file": "{{TlsDirectory}}/tls.crt", "key_file": "{{TlsDirectory}}/tls.key", "reload_interval": "1m",
                "client_ca_file": "{{TlsDirectory}}/ca.crt", "client_ca_file_reload": true } } } }
            },
            "processors": {
              "memory_limiter": { "check_interval": "1s", "limit_percentage": 80, "spike_limit_percentage": 15 },
              "batch": { "send_batch_size": 1 }
            },
            "exporters": { "nop": {} },
            "service": {
              "extensions": ["health_check", "file_storage"],
              "telemetry": {
                "logs": { "sampling": { "enabled": false } },
                "metrics": { "level": "normal", "readers": [
                  { "pull": { "exporter": { "prometheus": { "host": "127.0.0.1", "port": 8888 } } } }] }
              }
            }
          }
          """);

    private static TelemetryCredentialProblem? Fill(JsonObject settings, TelemetryExporterDestination destination)
    {
        var connection = destination.Connection;
        var credentials = destination.Credentials;
        if (TelemetryCredentialRules.CheckHeaders(credentials.Headers) is { } problem)
            return problem;

        var tls = new JsonObject();
        switch (connection.TlsMode)
        {
            case TelemetryDestinationTlsMode.SystemTrust:
                break;
            case TelemetryDestinationTlsMode.CustomCa:
                if (TelemetryCredentialRules.NormalizeCertificateAuthority(credentials.CertificateAuthority) is not
                    { } ca)
                    return TelemetryCredentialProblem.CertificateAuthority;
                tls["ca_pem"] = ca;
                break;
            case TelemetryDestinationTlsMode.Insecure:
                tls["insecure"] = true;
                break;
            default:
                throw new InvalidOperationException($"Unsupported TLS mode '{connection.TlsMode}'.");
        }

        settings["endpoint"] = Literal(Endpoint(connection));
        settings["tls"] = tls;
        settings["headers"] = new JsonObject(
            credentials.Headers
                .OrderBy(header => header.Key, StringComparer.Ordinal)
                .Select(header => KeyValuePair.Create(header.Key, (JsonNode?)Literal(header.Value))));
        settings["timeout"] = "10s";
        settings["retry_on_failure"] = Parse(
            """{ "initial_interval": "1s", "max_interval": "30s", "max_elapsed_time": "1h" }""");
        return null;
    }

    /// <summary>The exporter does not start with a gRPC address that has no port.</summary>
    private static string Endpoint(ExternalTelemetryConnection connection) => connection.Protocol switch
    {
        TelemetryDestinationProtocol.HttpProtobuf => connection.Endpoint,
        TelemetryDestinationProtocol.Grpc => new Uri(connection.Endpoint, UriKind.Absolute).GetComponents(
            UriComponents.Scheme | UriComponents.Host | UriComponents.StrongPort,
            UriFormat.UriEscaped),
        _ => throw new InvalidOperationException($"Unsupported protocol '{connection.Protocol}'."),
    };

    private static void AddDestinations(
        Dictionary<string, string> files,
        List<Exporter> exporters,
        long queueBytes)
    {
        var content = new StringBuilder();
        var file = 0;
        foreach (var exporter in exporters)
        {
            exporter.Settings["sending_queue"] = Parse(
                $$"""
                  {
                    "storage": "file_storage", "sizer": "bytes", "queue_size": {{queueBytes}}, "num_consumers": 1,
                    "batch": {
                      "sizer": "bytes", "min_size": {{MaximumRequestBytes / 4}}, "max_size": {{MaximumRequestBytes}},
                      "flush_timeout": "200ms"
                    }
                  }
                  """);
            var entry = $"\"{exporter.Name}\":{exporter.Settings.ToJsonString()}";
            if (content.Length > 0 && content.Length + entry.Length > DestinationsFileCharacters)
                Flush();
            content.Append(content.Length == 0 ? "" : ",").Append(entry);
        }

        if (content.Length > 0)
            Flush();
        return;

        void Flush()
        {
            files[string.Create(CultureInfo.InvariantCulture, $"destinations-{file++}.json")]
                = $"{{\"exporters\":{{{content}}}}}";
            content.Clear();
        }
    }

    /// <remarks>
    ///     Every destination has its own batch processor. It does not collect anything, but it answers before the queue of
    ///     the destination does, so a full queue drops data of that destination. Without it the agent would get the error
    ///     and send the whole request again, with the data of other destinations in it. Small requests are joined after the
    ///     queue, where a crash cannot lose them.
    /// </remarks>
    private static JsonObject Signal(string signal, List<Exporter> exporters)
    {
        var routed = exporters.Where(exporter => exporter.Resources[signal].Length > 0).ToArray();
        // An empty routing table is an error, and without a pipeline the senders would keep the data and try again.
        if (routed.Length == 0)
            return Service(new JsonObject { [signal] = Pipeline("otlp", "nop") });

        var table = new JsonArray();
        var pipelines = new JsonObject { [signal] = Pipeline("otlp", $"routing/{signal}", "memory_limiter") };
        foreach (var exporter in routed)
        {
            table.Add(
                (JsonNode)new JsonObject
                {
                    ["condition"] = Literal(
                        $"IsMatch(resource.attributes[\"vpole.resource.id\"], \"^({string.Join('|', exporter.Resources[signal])})$\")"),
                    ["pipelines"] = new JsonArray($"{signal}/{exporter.Id}"),
                });
            pipelines[$"{signal}/{exporter.Id}"] = Pipeline($"routing/{signal}", exporter.Name, "batch");
        }

        var configuration = Service(pipelines);
        configuration["connectors"] = new JsonObject
        {
            [$"routing/{signal}"] = new JsonObject { ["table"] = table },
        };
        return configuration;
    }

    private static JsonObject Service(JsonObject pipelines) =>
        new() { ["service"] = new JsonObject { ["pipelines"] = pipelines } };

    private static JsonObject Pipeline(
        string receiver,
        string exporter,
        params string[] processors)
    {
        var pipeline = new JsonObject
        {
            ["receivers"] = new JsonArray(receiver),
            ["exporters"] = new JsonArray(exporter),
        };
        if (processors.Length > 0)
            pipeline["processors"] = new JsonArray([.. processors.Select(processor => (JsonNode)processor)]);
        return pipeline;
    }

    /// <summary>
    ///     The collector replaces <c>${file:...}</c> and <c>${env:...}</c> in every value. Without this, the value of a tenant
    ///     could send the private key of the exporter to the endpoint of that tenant.
    /// </summary>
    private static string Literal(string value) => value.Replace("$", "$$", StringComparison.Ordinal);

    /// <summary>IDs become part of names and patterns that the collector interprets.</summary>
    private static string Id(string value) => value.Length == 24 && value.All(char.IsAsciiHexDigitLower)
        ? value
        : throw new ArgumentException("The exporter configuration needs canonical ObjectIds.", nameof(value));

    private static string[] Ids(IEnumerable<string> values) =>
    [
        .. values.Select(Id).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
    ];

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Files = [redacted], Queues = {Queues.Count}, Rejected = {Rejected.Count}");
        return true;
    }

    private sealed record Exporter(
        string Id,
        string Type,
        IReadOnlyDictionary<string, string[]> Resources,
        JsonObject Settings
    )
    {
        public string Name => $"{Type}/{Id}";
    }
}
