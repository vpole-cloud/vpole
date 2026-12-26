// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pole.Tests.Kubernetes.Telemetry;

internal sealed record TelemetryRoute(
    string DestinationId,
    string Endpoint,
    IReadOnlyList<string> ResourceIds,
    int QueueBytes = 8 * 1024 * 1024
);

/// <summary>
///     The exporter configuration by file name. Every file is one Secret, because a Kubernetes object holds at most 1 MiB.
/// </summary>
internal static class TelemetryExporterConfiguration
{
    private const string TlsDirectory = "/etc/vpole-telemetry/tls";
    private static readonly string[] Signals = ["logs", "metrics", "traces"];

    public static IReadOnlyDictionary<string, string> Build(IReadOnlyList<TelemetryRoute> routes)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["base.json"] = Base().ToJsonString(),
            ["destinations.json"] = Destinations(routes).ToJsonString(),
        };
        foreach (var signal in Signals)
            files[$"{signal}.json"] = Signal(signal, routes).ToJsonString();
        return files;
    }

    /// <remarks>
    ///     Every destination has its own batch processor. It answers before the queue of the destination does, so a full
    ///     queue drops data of that destination. Without it the agent would get the error and send the whole request again,
    ///     with the data of other destinations in it.
    /// </remarks>
    private static JsonObject Base() => Parse(
        $$"""
          {
            "extensions": {
              "health_check": { "endpoint": "${env:POD_IP}:13133" },
              "file_storage": { "directory": "/var/lib/vpole-telemetry", "create_directory": true }
            },
            "receivers": {
              "otlp": { "protocols": { "grpc": { "endpoint": "${env:POD_IP}:4317", "tls": {
                "cert_file": "{{TlsDirectory}}/tls.crt", "key_file": "{{TlsDirectory}}/tls.key", "reload_interval": "1m",
                "client_ca_file": "{{TlsDirectory}}/ca.crt", "client_ca_file_reload": true } } } }
            },
            "processors": {
              "memory_limiter": { "check_interval": "1s", "limit_percentage": 80, "spike_limit_percentage": 15 },
              "batch": { "timeout": "200ms" }
            },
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

    private static JsonObject Destinations(IReadOnlyList<TelemetryRoute> routes)
    {
        var exporters = new JsonObject();
        foreach (var route in routes)
            exporters[$"otlp_http/{route.DestinationId}"] = Parse(
                $$"""
                  {
                    "endpoint": {{JsonSerializer.Serialize(route.Endpoint)}},
                    "encoding": "json", "compression": "none", "timeout": "5s",
                    "retry_on_failure": { "initial_interval": "1s", "max_interval": "5s", "max_elapsed_time": "1h" },
                    "sending_queue": { "storage": "file_storage", "sizer": "bytes", "queue_size": {{route.QueueBytes}}, "num_consumers": 4 }
                  }
                  """);
        return new JsonObject { ["exporters"] = exporters };
    }

    private static JsonObject Signal(string signal, IReadOnlyList<TelemetryRoute> routes)
    {
        var table = new JsonArray();
        var connectors = new JsonObject
        {
            ["routing/" + signal] = new JsonObject { ["table"] = table },
        };
        var pipelines = new JsonObject
        {
            [signal] = Pipeline("otlp", $"routing/{signal}", "memory_limiter"),
        };
        foreach (var route in routes)
        {
            var id = route.DestinationId;
            table.Add(
                (JsonNode)new JsonObject
                {
                    // The collector reads $$ as a literal dollar sign.
                    ["condition"]
                        = $"IsMatch(resource.attributes[\"vpole.resource.id\"], \"^({string.Join('|', route.ResourceIds)})$$\")",
                    ["pipelines"] = new JsonArray($"{signal}/{id}"),
                });
            pipelines[$"{signal}/{id}"] = Pipeline($"routing/{signal}", $"otlp_http/{id}", "batch");
        }

        return new JsonObject
        {
            ["connectors"] = connectors,
            ["service"] = new JsonObject { ["pipelines"] = pipelines },
        };
    }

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

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
}
