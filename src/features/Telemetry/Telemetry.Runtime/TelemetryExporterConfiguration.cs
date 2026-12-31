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
    IReadOnlyDictionary<string, TelemetryExporterEntry> Entries,
    IReadOnlyDictionary<string, TelemetryDestinationSignals> SignalsOf,
    IReadOnlyList<RejectedTelemetryDestination> Rejected
)
{
    public const int OtlpPort = 4317;
    public const int HealthPort = 13133;
    public const string TlsDirectory = "/etc/vpole-telemetry/tls";
    public const string StateDirectory = "/var/lib/vpole-telemetry";

    /// <summary>Exporters are split over files of about this size. The signal files grow by about 25 bytes per ID.</summary>
    internal const int DestinationsFileCharacters = 512 * 1024;

    /// <summary>A queue has to take the largest request of a workload, which is 4 MiB, and more beside it.</summary>
    internal const int MinimumQueueBytes = 8 * 1024 * 1024;

    internal const int MaximumQueueBytes = 64 * 1024 * 1024;

    /// <summary>Destinations refuse requests that are too large, over gRPC those of more than 4 MiB by default.</summary>
    private const int MaximumRequestBytes = 1024 * 1024;

    /// <summary>Groups of one tenant that get a rule before a resource follows their default.</summary>
    internal const int MaximumGroupsOfTenant = 100;

    /// <summary>The same for all tenants together: about 50 KB in the file of a signal, a twentieth of its limit.</summary>
    internal const int MaximumGroups = 2_000;

    private const string DestinationsFile = "destinations-";
    private const string Queue = "sending_queue";
    private const string Logs = "logs";
    private const string Metrics = "metrics";
    private const string Traces = "traces";
    private const string ResourceId = "vpole.resource.id";
    private const string ResourceGroupId = "vpole.resource_group.id";
    private const string TenantId = "vpole.tenant.id";

    /// <summary>The pipeline of a signal for data that no destination may get.</summary>
    private const string Dropped = "dropped";

    // A full queue needs up to 2.3 times its size on disk, and its file never becomes smaller.
    private const int StorageShare = 3;

    private static readonly string[] Signals = [Logs, Metrics, Traces];

    /// <summary>
    ///     The queues that fit on the volume. With a full volume the exporter does not start again once it has to create a
    ///     queue, and then nobody's data is delivered.
    /// </summary>
    public static int MaximumQueues(long storageBytes) => (int)(storageBytes / StorageShare / MinimumQueueBytes);

    /// <param name="destinations">
    ///     Destinations of all tenants whose credentials may be used. One that no resource and no group uses is left
    ///     out.
    /// </param>
    /// <param name="ownChoices">Resources that do not follow the default of their group.</param>
    /// <param name="storageBytes">Size of the volume that holds all queues.</param>
    /// <param name="history">What the exporter used before.</param>
    public static TelemetryExporterConfiguration Create(
        IEnumerable<TelemetryExporterDestination> destinations,
        IEnumerable<string> ownChoices,
        long storageBytes,
        TelemetryExporterHistory history)
    {
        var rejected = new List<RejectedTelemetryDestination>();
        var accepted = new List<Exporter>();
        var queues = new List<string>();
        var signalsOf = new Dictionary<string, TelemetryDestinationSignals>(StringComparer.Ordinal);
        Candidate[] ordered =
        [
            .. WithGroupLimits([.. destinations])
                .Select(Candidate.Of)
                .OrderBy(item => item.Destination.DestinationId, StringComparer.Ordinal),
        ];
        var (withRoom, withSpareRoom) = Room(ordered, storageBytes);
        foreach (var candidate in ordered)
        {
            var (destination, resources, groups, used, waiting) = candidate;
            // Not a problem to report: these signals get their queues with the first resource that follows a group.
            if (!withSpareRoom.Contains(candidate))
                foreach (var signal in waiting)
                    groups[signal] = [];
            string[] signals = [.. Signals.Where(signal => resources[signal].Length > 0 || groups[signal].Length > 0)];
            if (signals.Length == 0)
                continue;

            var id = Id(destination.DestinationId);
            var (entry, problem) = Resolve(id, destination, history);
            if (used.Length > 0 && !withRoom.Contains(candidate))
                problem = TelemetryDestinationProblem.NoCapacity;
            // Data that already waits stays until the owner repairs the destination, so its queue counts too.
            if (problem != TelemetryDestinationProblem.NoCapacity)
                queues.AddRange(signals.Select(signal => $"exporter_{entry.Type}_{id}_{signal}"));
            if (problem is { } reason)
            {
                rejected.Add(new RejectedTelemetryDestination(id, reason));
                continue;
            }

            accepted.Add(
                new Exporter(id, entry, resources, destination.Groups is { } own ? Id(own.TenantId) : null, groups));
            signalsOf.Add(
                id,
                new TelemetryDestinationSignals(
                    signals.Contains(Logs),
                    signals.Contains(Metrics),
                    signals.Contains(Traces)));
        }

        var queueBytes = Math.Clamp(
            storageBytes / StorageShare / Math.Max(queues.Count, 1),
            MinimumQueueBytes,
            MaximumQueueBytes);
        var files = new Dictionary<string, string>(StringComparer.Ordinal) { ["base.json"] = Base().ToJsonString() };
        AddDestinations(files, accepted, queueBytes);
        var exceptions = Ids(ownChoices);
        foreach (var signal in Signals)
            files[$"{signal}.json"] = Signal(signal, accepted, exceptions).ToJsonString();
        return new TelemetryExporterConfiguration(
            files,
            queues,
            accepted.ToDictionary(exporter => exporter.Id, exporter => exporter.Entry, StringComparer.Ordinal),
            signalsOf,
            rejected);
    }

    /// <summary>The entries of a configuration that <see cref="Create" /> has written, by destination.</summary>
    public static IReadOnlyDictionary<string, TelemetryExporterEntry> ReadEntries(
        IReadOnlyDictionary<string, string> files)
    {
        var entries = new Dictionary<string, TelemetryExporterEntry>(StringComparer.Ordinal);
        foreach (var file in files.Where(file => file.Key.StartsWith(DestinationsFile, StringComparison.Ordinal)))
        foreach (var (name, value) in Parse(file.Value)["exporters"]!.AsObject())
        {
            var settings = value!.DeepClone().AsObject();
            settings.Remove(Queue);
            var parts = name.Split('/');
            entries.Add(parts[1], new TelemetryExporterEntry(parts[0], settings));
        }

        return entries;
    }

    /// <summary>
    ///     All tenants share the file of a signal, and quotas do not limit groups. So a group in which nobody follows the
    ///     default gets a rule only when it is one of the oldest. Its place does not depend on who follows it: the first
    ///     resource of a group with a rule then changes nothing, also not for another group.
    /// </summary>
    private static IEnumerable<TelemetryExporterDestination> WithGroupLimits(
        TelemetryExporterDestination[] destinations)
    {
        var groups = destinations.Select(item => item.Groups).OfType<TelemetryExporterGroups>().ToArray();
        // IDs begin with their creation time.
        var kept = groups.GroupBy(item => item.TenantId, StringComparer.Ordinal)
            .SelectMany(tenant => tenant.SelectMany(item => item.Logs.Concat(item.Metrics).Concat(item.Traces))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Take(MaximumGroupsOfTenant))
            .Order(StringComparer.Ordinal)
            .Take(MaximumGroups)
            .Concat(groups.SelectMany(item => item.Followed))
            .ToHashSet(StringComparer.Ordinal);
        return destinations.Select(item => item.Groups is { } used
            ? item with
            {
                Groups = used with
                {
                    Logs = [.. used.Logs.Where(kept.Contains)],
                    Metrics = [.. used.Metrics.Where(kept.Contains)],
                    Traces = [.. used.Traces.Where(kept.Contains)],
                },
            }
            : item);
    }

    /// <summary>
    ///     A tenant can create any number of groups with a default, but only as many resources as its quota allows. So a
    ///     signal that only waits for a first resource gets its queue only while every queue can have its full size. It never
    ///     makes the queue of another one smaller, and the first resource of its groups then changes nothing.
    /// </summary>
    private static (HashSet<Candidate> ForUsed, HashSet<Candidate> ForWaiting) Room(
        Candidate[] ordered,
        long storageBytes)
    {
        var queues = 0;
        // IDs begin with their creation time, so a new destination never takes the place of an older one.
        var used = Take(ordered, item => item.Used.Length, MaximumQueues(storageBytes));
        var waiting = Take(
            ordered.Where(item => item.Used.Length == 0 || used.Contains(item)),
            item => item.Waiting.Length,
            (int)(storageBytes / StorageShare / MaximumQueueBytes));
        return (used, waiting);

        HashSet<Candidate> Take(
            IEnumerable<Candidate> candidates,
            Func<Candidate, int> size,
            int capacity)
        {
            var taken = new HashSet<Candidate>(ReferenceEqualityComparer.Instance);
            foreach (var candidate in candidates.Where(item => size(item) > 0))
            {
                if (queues + size(candidate) > capacity)
                    continue;
                queues += size(candidate);
                taken.Add(candidate);
            }

            return taken;
        }
    }

    private static (TelemetryExporterEntry Entry, TelemetryDestinationProblem? Problem) Resolve(
        string id,
        TelemetryExporterDestination destination,
        TelemetryExporterHistory history)
    {
        var entry = new TelemetryExporterEntry(
            destination.Connection.Protocol == TelemetryDestinationProtocol.Grpc ? "otlp_grpc" : "otlp_http",
            new JsonObject());
        if (destination.Credentials is { } credentials)
        {
            if (Fill(entry.Settings, destination.Connection, credentials) is { } problem)
                return (entry, problem);
        }
        else if (history.Entries.TryGetValue(id, out var current))
            entry = current;
        else
            return (entry, TelemetryDestinationProblem.CredentialsUnavailable);

        return history.LeftOut.TryGetValue(id, out var fingerprint) && fingerprint == entry.Fingerprint()
            ? (entry, TelemetryDestinationProblem.StopsExporter)
            : (entry, null);
    }

    /// <remarks>
    ///     The pipeline <c>metrics/self</c> prints what each queue has delivered and lost since the last time, and
    ///     <see cref="TelemetryDeliveryReader" /> reads it from the log. Other attributes stay out of it: one is the path of
    ///     the destination, which can be a secret.
    /// </remarks>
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
                "client_ca_file": "{{TlsDirectory}}/ca.crt", "client_ca_file_reload": true } } } },
              "prometheus/self": { "config": { "scrape_configs": [{
                "job_name": "self", "scrape_interval": "15s", "scrape_timeout": "5s",
                "static_configs": [{ "targets": ["127.0.0.1:8888"] }],
                "metric_relabel_configs": [{ "action": "keep", "source_labels": ["__name__", "exporter"],
                  "regex": "otelcol_exporter_(sent|send_failed|enqueue_failed)_[a-z_]+;otlp_.+" }]
              }] } }
            },
            "processors": {
              "memory_limiter": { "check_interval": "1s", "limit_percentage": 80, "spike_limit_percentage": 15 },
              "batch": { "send_batch_size": 1 },
              "cumulative_to_delta/self": { "initial_value": "keep" },
              "filter/self": { "error_mode": "propagate", "metrics": { "datapoint": [
                "metric.type != METRIC_DATA_TYPE_SUM or value_double == 0"] } },
              "transform/self": { "error_mode": "propagate", "metric_statements": [
                { "context": "resource", "statements": ["keep_keys(resource.attributes, [])"] },
                { "context": "datapoint", "statements": ["keep_keys(datapoint.attributes, [\"exporter\"])"] }] }
            },
            "exporters": {
              "nop": {},
              "debug/self": { "verbosity": "normal", "use_internal_logger": false, "sending_queue": { "enabled": false } }
            },
            "service": {
              "extensions": ["health_check", "file_storage"],
              "telemetry": {
                "logs": { "sampling": { "enabled": false } },
                "metrics": { "level": "normal", "readers": [
                  { "pull": { "exporter": { "prometheus": { "host": "127.0.0.1", "port": 8888 } } } }] }
              },
              "pipelines": { "metrics/self": {
                "receivers": ["prometheus/self"],
                "processors": ["cumulative_to_delta/self", "filter/self", "transform/self"],
                "exporters": ["debug/self"]
              } }
            }
          }
          """);

    private static TelemetryDestinationProblem? Fill(
        JsonObject settings,
        ExternalTelemetryConnection connection,
        TelemetryDestinationCredentials credentials)
    {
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
                    return TelemetryDestinationProblem.CertificateAuthority;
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
            var settings = exporter.Entry.Settings.DeepClone().AsObject();
            settings[Queue] = Parse(
                $$"""
                  {
                    "storage": "file_storage", "sizer": "bytes", "queue_size": {{queueBytes}}, "num_consumers": 1,
                    "batch": {
                      "sizer": "bytes", "min_size": {{MaximumRequestBytes / 4}}, "max_size": {{MaximumRequestBytes}},
                      "flush_timeout": "200ms"
                    }
                  }
                  """);
            var entry = $"\"{exporter.Name}\":{settings.ToJsonString()}";
            if (content.Length > 0 && content.Length + entry.Length > DestinationsFileCharacters)
                Flush();
            content.Append(content.Length == 0 ? "" : ",").Append(entry);
        }

        if (content.Length > 0)
            Flush();
        return;

        void Flush()
        {
            files[string.Create(CultureInfo.InvariantCulture, $"{DestinationsFile}{file++}.json")]
                = $"{{\"exporters\":{{{content}}}}}";
            content.Clear();
        }
    }

    /// <remarks>
    ///     Every destination has its own batch processor. It does not collect anything, but it answers before the queue of
    ///     the destination does, so a full queue drops data of that destination. Without it the agent would get the error
    ///     and send the whole request again, with the data of other destinations in it. Small requests are joined after the
    ///     queue, where a crash cannot lose them.
    ///     <para>
    ///         The first condition that matches decides. The groups come last, for resources that the exporter does not know.
    ///         So a resource with a choice of its own has to be caught before them, also when its destination is left out.
    ///     </para>
    /// </remarks>
    private static JsonObject Signal(
        string signal,
        List<Exporter> exporters,
        string[] ownChoices)
    {
        var chosen = exporters.Where(exporter => exporter.Resources[signal].Length > 0).ToArray();
        var defaults = exporters.Where(exporter => exporter.Groups[signal].Length > 0).ToArray();
        // An empty routing table is an error, and without a pipeline the senders would keep the data and try again.
        if (chosen.Length == 0 && defaults.Length == 0)
            return Service(new JsonObject { [signal] = Pipeline("otlp", "nop") });

        var table = new JsonArray();
        var pipelines = new JsonObject { [signal] = Pipeline("otlp", $"routing/{signal}", "memory_limiter") };
        foreach (var exporter in chosen)
            Route(Matches(ResourceId, exporter.Resources[signal]), exporter.Id);
        string[] dropped = defaults.Length == 0
            ? []
            : [.. ownChoices.Except(chosen.SelectMany(exporter => exporter.Resources[signal]), StringComparer.Ordinal)];
        if (dropped.Length > 0)
        {
            Route(Matches(ResourceId, dropped), Dropped);
            pipelines[$"{signal}/{Dropped}"] = Pipeline($"routing/{signal}", "nop");
        }

        // The labels of the pod give both IDs, so nothing leaves its tenant.
        foreach (var exporter in defaults)
            Route(
                $"{Attribute(TenantId)} == \"{exporter.TenantId}\" and {Matches(ResourceGroupId, exporter.Groups[signal])}",
                exporter.Id);
        foreach (var exporter in chosen.Union(defaults))
            pipelines[$"{signal}/{exporter.Id}"] = Pipeline($"routing/{signal}", exporter.Name, "batch");

        var configuration = Service(pipelines);
        configuration["connectors"] = new JsonObject
        {
            [$"routing/{signal}"] = new JsonObject { ["table"] = table },
        };
        return configuration;

        void Route(string condition, string pipeline) => table.Add(
            (JsonNode)new JsonObject
            {
                ["condition"] = Literal(condition),
                ["pipelines"] = new JsonArray($"{signal}/{pipeline}"),
            });
    }

    private static string Attribute(string name) => $"resource.attributes[\"{name}\"]";

    private static string Matches(string attribute, string[] ids) =>
        $"IsMatch({Attribute(attribute)}, \"^({string.Join('|', ids)})$\")";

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

    /// <summary>A destination with its senders by signal.</summary>
    /// <param name="Used">Signals that at least one resource sends.</param>
    /// <param name="Waiting">Other signals, which only groups send in which nobody follows the default.</param>
    private sealed record Candidate(
        TelemetryExporterDestination Destination,
        Dictionary<string, string[]> Resources,
        Dictionary<string, string[]> Groups,
        string[] Used,
        string[] Waiting
    )
    {
        public static Candidate Of(TelemetryExporterDestination destination)
        {
            var resources = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                [Logs] = Ids(destination.Resources.Logs),
                [Metrics] = Ids(destination.Resources.Metrics),
                [Traces] = Ids(destination.Resources.Traces),
            };
            var groups = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                [Logs] = Ids(destination.Groups?.Logs ?? []),
                [Metrics] = Ids(destination.Groups?.Metrics ?? []),
                [Traces] = Ids(destination.Groups?.Traces ?? []),
            };
            var followed = Ids(destination.Groups?.Followed ?? []).ToHashSet(StringComparer.Ordinal);
            string[] used =
            [
                .. Signals.Where(signal => resources[signal].Length > 0 || groups[signal].Any(followed.Contains)),
            ];
            return new Candidate(
                destination,
                resources,
                groups,
                used,
                [.. Signals.Where(signal => groups[signal].Length > 0).Except(used)]);
        }
    }

    private sealed record Exporter(
        string Id,
        TelemetryExporterEntry Entry,
        IReadOnlyDictionary<string, string[]> Resources,
        string? TenantId,
        IReadOnlyDictionary<string, string[]> Groups
    )
    {
        public string Name => $"{Entry.Type}/{Id}";
    }
}
