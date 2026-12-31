// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Runtime;
using Xunit;

namespace Pole.Features.Telemetry.Tests;

public sealed class TelemetryExporterTests
{
    private const long Storage = 10L << 30;

    private static readonly TelemetryExporterSettings Settings = new(
        TelemetryExporterSettings.DefaultImage,
        TelemetryExporterSettings.DefaultCleanupImage,
        "telemetry-export",
        "standard",
        10);

    [Fact]
    public void Each_signal_reaches_only_the_destinations_of_its_resources()
    {
        var both = Destination(1, new([Id(11), Id(10)], [Id(10)], []));
        var logs = Destination(2, new([Id(12)], [], []), protocol: TelemetryDestinationProtocol.Grpc);

        var configuration = Create(both, logs);

        var table = Read(configuration, "logs.json")["connectors"]!["routing/logs"]!["table"]!.AsArray();
        Assert.Equal(
            [
                $"IsMatch(resource.attributes[\"vpole.resource.id\"], \"^({Id(10)}|{Id(11)})$$\")",
                $"IsMatch(resource.attributes[\"vpole.resource.id\"], \"^({Id(12)})$$\")",
            ],
            table.Select(route => (string)route!["condition"]!));
        var metrics = Read(configuration, "metrics.json");
        Assert.Single(metrics["connectors"]!["routing/metrics"]!["table"]!.AsArray());
        Assert.Equal(
            $"otlp_http/{Id(1)}",
            (string)metrics["service"]!["pipelines"]![$"metrics/{Id(1)}"]!["exporters"]![0]!);
        Assert.Equal(
            [
                $"exporter_otlp_http_{Id(1)}_logs", $"exporter_otlp_http_{Id(1)}_metrics",
                $"exporter_otlp_grpc_{Id(2)}_logs",
            ],
            configuration.Queues);
        Assert.Empty(configuration.Rejected);
    }

    /// <summary>The first condition that matches decides, so the order is part of the rule.</summary>
    [Fact]
    public void The_default_of_a_group_gets_only_resources_without_a_choice_of_their_own()
    {
        var byDefault = Destination(1, new([], [Id(13)], [])) with
        {
            Groups = new TelemetryExporterGroups(Id(900), [Id(21), Id(20)], [Id(20)], [], [Id(20)]),
        };
        var chosen = Destination(2, new([Id(11)], [], []));
        var unusable = Destination(3, new([Id(12)], [], []), headers: new() { ["authorization"] = "line\n" });

        var configuration = TelemetryExporterConfiguration.Create(
            [byDefault, chosen, unusable],
            [Id(13), Id(12), Id(11), Id(10)],
            Storage,
            TelemetryExporterHistory.None);

        Assert.Equal(
            [
                (Resources(11), $"logs/{Id(2)}"),
                // It sends nothing, its destination is left out, and one sends only its metrics to the default.
                (Resources(10, 12, 13), "logs/dropped"),
                (Groups(900, 20, 21), $"logs/{Id(1)}"),
            ],
            Table(configuration, "logs"));
        Assert.Equal(
            [
                (Resources(13), $"metrics/{Id(1)}"), (Resources(10, 11, 12), "metrics/dropped"),
                (Groups(900, 20), $"metrics/{Id(1)}"),
            ],
            Table(configuration, "metrics"));
        Assert.Null(Read(configuration, "traces.json")["connectors"]);
        var pipelines = Read(configuration, "logs.json")["service"]!["pipelines"]!;
        Assert.Equal("nop", (string)pipelines["logs/dropped"]!["exporters"]![0]!);
        Assert.Equal([Id(3)], configuration.Rejected.Select(item => item.DestinationId));
        return;

        static string Resources(params int[] ids) =>
            $"IsMatch(resource.attributes[\"vpole.resource.id\"], \"^({string.Join('|', ids.Select(Id))})$$\")";

        static string Groups(int tenant, params int[] ids) =>
            $"resource.attributes[\"vpole.tenant.id\"] == \"{Id(tenant)}\" and " +
            $"IsMatch(resource.attributes[\"vpole.resource_group.id\"], \"^({string.Join('|', ids.Select(Id))})$$\")";
    }

    [Fact]
    public void Without_a_usable_default_data_of_unknown_resources_is_dropped()
    {
        var unusable = Destination(1, new([], [], []), headers: new() { ["authorization"] = "line\n" }) with
        {
            Groups = new TelemetryExporterGroups(Id(900), [Id(20)], [], [], [Id(20)]),
        };

        var configuration = TelemetryExporterConfiguration.Create(
            [unusable, Destination(2, new([Id(11)], [], []))],
            [Id(10), Id(11)],
            Storage,
            TelemetryExporterHistory.None);

        // No other rule: what matches none goes nowhere.
        Assert.Equal([$"logs/{Id(2)}"], Table(configuration, "logs").Select(route => route.Pipeline));
        Assert.Null(Read(configuration, "logs.json")["connectors"]!["routing/logs"]!["default_pipelines"]);
    }

    /// <summary>The first service of the group must find the exporter ready for it, and must not replace it.</summary>
    [Fact]
    public void A_default_has_its_queues_before_the_group_has_a_service()
    {
        var before = Create(Default(1, inUse: false), Destination(2));

        Assert.Equal([$"exporter_otlp_http_{Id(1)}_logs", $"exporter_otlp_http_{Id(2)}_logs"], before.Queues);
        Assert.Equal(before.Files, Create(Default(1, inUse: true), Destination(2)).Files);
    }

    /// <summary>
    ///     A tenant can create any number of groups. Their defaults take only room that leaves every queue its full size.
    /// </summary>
    [Theory]
    [InlineData(2, 2)]
    [InlineData(4, 0)]
    [InlineData(5, 0)]
    [InlineData(32, 0)]
    public void A_default_that_nobody_follows_takes_no_room_from_others(int inUse, int expected)
    {
        // Room for 4 queues of the full size, or for 32 of the smallest one.
        const long storage = 768L << 20;
        TelemetryExporterDestination[] others = [.. Enumerable.Range(100, inUse).Select(index => Destination(index))];
        // Older than all others, so only the rule about their use can put them last.
        TelemetryExporterDestination[] unused =
            [.. Enumerable.Range(1, 10).Select(index => Default(index, inUse: false))];

        var alone = Configure(others);
        var together = Configure([.. unused, .. others]);

        Assert.Equal(expected, together.Queues.Count - alone.Queues.Count);
        Assert.Empty(together.Rejected);
        Assert.All(
            others,
            destination => Assert.Equal(
                QueueSize(alone, destination.DestinationId),
                QueueSize(together, destination.DestinationId)));
        Assert.Equal(
            unused.Take(expected).Select(item => item.DestinationId),
            together.Entries.Keys.Except(alone.Entries.Keys).Order(StringComparer.Ordinal));
        // The first service that follows a default gives it the same right as others have.
        if (inUse < 32)
            Assert.Contains(Id(10), Configure([.. unused[..^1], Default(10, inUse: true), .. others]).Entries.Keys);
        return;

        static TelemetryExporterConfiguration Configure(TelemetryExporterDestination[] destinations) =>
            TelemetryExporterConfiguration.Create(destinations, [], storage, TelemetryExporterHistory.None);
    }

    /// <summary>
    ///     The same for a destination that one service uses: signals that only its empty groups would send have to wait.
    /// </summary>
    [Theory]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 1)]
    [InlineData(32, 1)]
    [InlineData(32, 32)]
    public void Empty_groups_add_no_signals_to_a_destination_in_use_at_the_cost_of_others(int inUse, int withGroup)
    {
        const long storage = 768L << 20;
        TelemetryExporterDestination[] before = [.. Enumerable.Range(1, inUse).Select(index => Destination(index))];
        TelemetryExporterDestination[] after =
        [
            .. before.Select((item, index) => index + 1 == withGroup
                ? item with { Groups = new TelemetryExporterGroups(Id(900), [Id(20)], [Id(20)], [Id(20)], []) }
                : item),
        ];

        var alone = Configure(before);
        var together = Configure(after);

        Assert.Empty(together.Rejected);
        Assert.All(
            before,
            item => Assert.Equal(QueueSize(alone, item.DestinationId), QueueSize(together, item.DestinationId)));
        var room = inUse == 2;
        Assert.Equal(alone.Queues.Count + (room ? 2 : 0), together.Queues.Count);
        Assert.Equal(new TelemetryDestinationSignals(true, room, room), together.SignalsOf[Id(withGroup)]);
        // Its logs have a queue anyway, so the group has its rule for them. Metrics have a rule only with a queue.
        Assert.Contains(Table(together, "logs"), route => route.Condition.Contains(Id(20)));
        Assert.Equal(room, together.Files["metrics.json"].Contains(Id(20)));
        if (room)
            Assert.Equal(
                together.Files,
                Configure(
                    [
                        .. after.Select(item => item.Groups is { } groups
                            ? item with { Groups = groups with { Followed = [Id(20)] } }
                            : item),
                    ])
                    .Files);
        return;

        static TelemetryExporterConfiguration Configure(TelemetryExporterDestination[] destinations) =>
            TelemetryExporterConfiguration.Create(destinations, [], storage, TelemetryExporterHistory.None);
    }

    /// <summary>All tenants share the file of a signal, and a tenant can create any number of groups.</summary>
    [Fact]
    public void Groups_that_nobody_follows_take_only_a_limited_part_of_the_shared_file()
    {
        const int limit = TelemetryExporterConfiguration.MaximumGroupsOfTenant;
        // One tenant with a destination in use, far more groups than the limit, and services in the newest two.
        int[] many = [.. Enumerable.Range(10_000, 5 * limit)];
        var greedy = Of(1, 900, many, many[^2..]);
        var other = Of(2, 901, [90_000, 90_001], []);

        var before = Create(greedy, other);

        Assert.Equal([.. many[..limit], .. many[^2..]], Rule(before, 1));
        Assert.Equal([90_000, 90_001], Rule(before, 2));
        // The first service of a group with a rule changes nothing. That of another group needs a new revision.
        Assert.Equal(before.Files, Create(Of(1, 900, many, [many[0], .. many[^2..]]), other).Files);
        var after = Create(Of(1, 900, many, [many[limit], .. many[^2..]]), other);
        Assert.Equal([.. many[..(limit + 1)], .. many[^2..]], Rule(after, 1));

        // Many such tenants have a common limit, and followed groups do not count for it.
        var tenants = Enumerable.Range(1, 30)
            .Select(tenant => Of(
                tenant,
                900 + tenant,
                [.. Enumerable.Range(1_000 * tenant, limit + 10)],
                [1_000 * tenant + limit]))
            .ToArray();
        var full = Create(tenants);
        Assert.Equal(
            TelemetryExporterConfiguration.MaximumGroups + tenants.Length,
            tenants.Select((_, index) => Rule(full, index + 1).Length).Sum());
        Assert.All(tenants, (_, index) => Assert.Contains(1_000 * (index + 1) + limit, Rule(full, index + 1)));
        return;

        static TelemetryExporterDestination Of(
            int id,
            int tenant,
            int[] groups,
            int[] followed) => Destination(id, new([], [], [])) with
        {
            Groups = new TelemetryExporterGroups(Id(tenant), [.. groups.Select(Id)], [], [], [.. followed.Select(Id)]),
        };

        static int[] Rule(TelemetryExporterConfiguration configuration, int destination) =>
        [
            .. Table(configuration, "logs")
                .Where(route => route.Pipeline == $"logs/{Id(destination)}")
                .SelectMany(route => Regex.Matches(route.Condition.Split("resource_group.id")[1], "[0-9a-f]{24}"))
                .Select(match => Convert.ToInt32(match.Value[^8..], 16)),
        ];
    }

    /// <summary>The number in the README of the feature. Kubernetes refuses a Secret of more than 1 MiB.</summary>
    [Fact]
    public void The_file_of_a_signal_holds_30_000_resources_beside_all_waiting_groups()
    {
        const int destinations = 280;
        int[] resources = [.. Enumerable.Range(100_000, 30_000)];

        var configuration = TelemetryExporterConfiguration.Create(
            Enumerable.Range(1, destinations)
                .Select(index =>
                {
                    string[] own = [.. resources.Where(id => id % destinations == index - 1).Select(Id)];
                    string[] groups = [.. Enumerable.Range(1_000 * index, 200).Select(Id)];
                    return Destination(index, new([.. own], [.. own], [.. own])) with
                    {
                        Groups = new TelemetryExporterGroups(
                            Id(500_000 + index),
                            [.. groups],
                            [.. groups],
                            [.. groups],
                            []),
                    };
                }),
            resources.Select(Id),
            20L << 30,
            TelemetryExporterHistory.None);

        Assert.Empty(configuration.Rejected);
        Assert.All(
            configuration.Files,
            file => Assert.True(
                Encoding.UTF8.GetByteCount(file.Value) < 1_000_000,
                $"{file.Key} has {Encoding.UTF8.GetByteCount(file.Value)} bytes."));
    }

    [Fact]
    public void A_signal_without_destinations_is_accepted_and_dropped()
    {
        foreach (var configuration in (TelemetryExporterConfiguration[])
                 [Create(), Create(Destination(1, new([], [], [])))])
        {
            Assert.Equal(["base.json", "logs.json", "metrics.json", "traces.json"], configuration.Files.Keys.Order());
            Assert.Empty(configuration.Queues);
            var traces = Read(configuration, "traces.json");
            Assert.Null(traces["connectors"]);
            Assert.Equal("nop", (string)traces["service"]!["pipelines"]!["traces"]!["exporters"]![0]!);
        }
    }

    [Theory]
    [InlineData("https://otlp.example.com", "https://otlp.example.com:443")]
    [InlineData("https://otlp.example.com:4317/", "https://otlp.example.com:4317")]
    [InlineData("http://otlp.example.com", "http://otlp.example.com:80")]
    [InlineData("https://[2001:db8::1]", "https://[2001:db8::1]:443")]
    public void A_grpc_address_always_has_a_port(string endpoint, string expected)
    {
        var configuration = Create(Destination(1, endpoint: endpoint, protocol: TelemetryDestinationProtocol.Grpc));

        Assert.Equal(expected, (string)Exporter(configuration, "otlp_grpc", 1)["endpoint"]!);
    }

    [Fact]
    public void Values_of_a_tenant_are_never_expressions_of_the_collector()
    {
        var configuration = Create(
            Destination(
                1,
                endpoint: "https://otlp.example.com/$HOME",
                headers: new() { ["x-key"] = "${file:/etc/vpole-telemetry/tls/tls.key}", ["x-dollar"] = "$$" }));

        var exporter = Exporter(configuration, "otlp_http", 1);
        Assert.Equal("https://otlp.example.com/$$HOME", (string)exporter["endpoint"]!);
        Assert.Equal("$${file:/etc/vpole-telemetry/tls/tls.key}", (string)exporter["headers"]!["x-key"]!);
        Assert.Equal("$$$$", (string)exporter["headers"]!["x-dollar"]!);
    }

    [Theory]
    [InlineData("token\n")]
    [InlineData("a\r\nb: c")]
    [InlineData("naïve")]
    [InlineData("😀")]
    [InlineData("\0")]
    public void An_unusable_header_value_costs_only_its_own_destination(string value)
    {
        var configuration = Create(Destination(1, headers: new() { ["x-key"] = value }), Destination(2));

        Assert.Equal(
            [new RejectedTelemetryDestination(Id(1), TelemetryDestinationProblem.HeaderValue)],
            configuration.Rejected);
        Assert.DoesNotContain(configuration.Files.Values, file => file.Contains(Id(1), StringComparison.Ordinal));
        Assert.NotNull(Exporter(configuration, "otlp_http", 2));
        // Its data waits until the owner repairs the value.
        Assert.Contains($"exporter_otlp_http_{Id(1)}_logs", configuration.Queues);
    }

    [Fact]
    public void Header_values_have_a_common_limit()
    {
        var configuration = Create(
            Destination(1, headers: new() { ["a"] = new string('x', 9_000), ["b"] = new string('x', 9_000) }));

        Assert.Equal(TelemetryDestinationProblem.HeadersTooLarge, Assert.Single(configuration.Rejected).Problem);
    }

    [Fact]
    public void A_certificate_authority_keeps_only_certificates_that_the_exporter_reads()
    {
        var usable = Certificate(ECCurve.NamedCurves.nistP256);
        var otherCurve = Certificate(ECCurve.NamedCurves.brainpoolP256r1);
        var negativeSerial = Certificate(ECCurve.NamedCurves.nistP256, negativeSerial: true);

        var accepted = Create(CustomCa(1, $"# our authority\n{otherCurve}\n{usable}\n{negativeSerial}"));
        Assert.Equal(usable, (string)Exporter(accepted, "otlp_http", 1)["tls"]!["ca_pem"]!);

        foreach (var unusable in (string?[])[null, "", "garbage", otherCurve, negativeSerial])
            Assert.Equal(
                [new RejectedTelemetryDestination(Id(1), TelemetryDestinationProblem.CertificateAuthority)],
                Create(CustomCa(1, unusable)).Rejected);
    }

    [Fact]
    public void The_order_of_the_input_does_not_change_the_files()
    {
        TelemetryExporterDestination[] destinations =
        [
            Destination(1, new([Id(10), Id(11)], [], []), headers: new() { ["a"] = "1", ["b"] = "2" }),
            Destination(2, new([], [Id(12)], [Id(12)])),
        ];
        var reversed = destinations.Reverse()
            .Select(item =>
                item with { Resources = item.Resources with { Logs = [.. item.Resources.Logs.Reverse()] } });

        Assert.Equal(
            Create(destinations).Files.OrderBy(file => file.Key),
            TelemetryExporterConfiguration.Create(reversed, [], Storage, TelemetryExporterHistory.None)
                .Files
                .OrderBy(file => file.Key));
    }

    [Fact]
    public void A_large_installation_fits_into_kubernetes_objects()
    {
        var destinations = Enumerable.Range(1, 500)
            .Select(index =>
            {
                ImmutableArray<string> resources =
                    [.. Enumerable.Range(0, 10).Select(resource => Id(1_000 * index + resource))];
                return Destination(
                    index,
                    new(resources, resources, resources),
                    headers: new() { ["authorization"] = new string('x', 8_000) });
            })
            .ToArray();

        var configuration = TelemetryExporterConfiguration.Create(
            destinations,
            [],
            40L << 30,
            TelemetryExporterHistory.None);

        Assert.All(configuration.Files.Values, file => Assert.True(Encoding.UTF8.GetByteCount(file) < 1_000_000));
        var files = configuration.Files
            .Where(file => file.Key.StartsWith("destinations-", StringComparison.Ordinal))
            .SelectMany(file => JsonNode.Parse(file.Value)!["exporters"]!.AsObject().Select(exporter => exporter.Key))
            .ToArray();
        Assert.Equal(500, files.Distinct().Count());
        Assert.Equal(500, files.Length);
        Assert.Equal(1_500, configuration.Queues.Count);
    }

    /// <summary>A destination that does not answer keeps in memory what its consumers took from the queue.</summary>
    [Fact]
    public void What_a_destination_can_keep_in_memory_is_limited_by_size()
    {
        var queue = Exporter(Create(Destination(1)), "otlp_http", 1)["sending_queue"]!;

        Assert.Equal(1, (int)queue["num_consumers"]!);
        Assert.Equal("bytes", (string)queue["batch"]!["sizer"]!);
        Assert.InRange((int)queue["batch"]!["max_size"]!, 1, 4 * 1024 * 1024);
    }

    [Theory]
    [InlineData(1, 10, TelemetryExporterConfiguration.MaximumQueueBytes)]
    [InlineData(100, 10, 10L * 1024 * 1024 * 1024 / 3 / 100)]
    [InlineData(128, 3, TelemetryExporterConfiguration.MinimumQueueBytes)]
    public void All_queues_together_fill_a_third_of_the_volume(
        int destinations,
        int gib,
        long expected)
    {
        var configuration = TelemetryExporterConfiguration.Create(
            Enumerable.Range(1, destinations).Select(index => Destination(index)),
            [],
            (long)gib << 30,
            TelemetryExporterHistory.None);

        Assert.Equal(expected, (long)Exporter(configuration, "otlp_http", 1)["sending_queue"]!["queue_size"]!);
    }

    [Fact]
    public void Destinations_without_room_on_the_volume_are_left_out_and_older_ones_stay()
    {
        var resources = new TelemetryExporterResources([Id(10)], [Id(10)], [Id(10)]);
        // 1 GiB has room for 42 queues.
        var configuration = TelemetryExporterConfiguration.Create(
            Enumerable.Range(1, 16).Reverse().Select(index => Destination(index, resources)),
            [],
            1L << 30,
            TelemetryExporterHistory.None);

        Assert.Equal(42, TelemetryExporterConfiguration.MaximumQueues(1L << 30));
        Assert.Equal(42, configuration.Queues.Count);
        Assert.Equal(
            [
                new RejectedTelemetryDestination(Id(15), TelemetryDestinationProblem.NoCapacity),
                new RejectedTelemetryDestination(Id(16), TelemetryDestinationProblem.NoCapacity),
            ],
            configuration.Rejected);
    }

    [Fact]
    public void Settings_stay_while_new_credentials_cannot_be_decrypted()
    {
        var before = Create(
            Destination(1, headers: new() { ["x-key"] = "$old" }),
            Destination(2, protocol: TelemetryDestinationProtocol.Grpc));
        var locked = Destination(1, new([Id(10)], [Id(11)], []), "https://other.example.com") with
        {
            Credentials = null,
        };

        var after = TelemetryExporterConfiguration.Create(
            [locked],
            [],
            Storage,
            TelemetryExporterHistory.None with { Entries = TelemetryExporterConfiguration.ReadEntries(before.Files) });

        Assert.Empty(after.Rejected);
        var exporter = Exporter(after, "otlp_http", 1);
        // The old value never goes to a new address.
        Assert.Equal("https://otlp.example.com", (string)exporter["endpoint"]!);
        Assert.Equal("$$old", (string)exporter["headers"]!["x-key"]!);
        Assert.NotNull(exporter["sending_queue"]);
        Assert.Equal(before.Entries[Id(1)].Fingerprint(), after.Entries[Id(1)].Fingerprint());
        Assert.Contains(Id(11), after.Files["metrics.json"], StringComparison.Ordinal);

        Assert.Equal(
            [new RejectedTelemetryDestination(Id(1), TelemetryDestinationProblem.CredentialsUnavailable)],
            Create(locked).Rejected);
    }

    [Fact]
    public void Settings_that_stopped_the_exporter_are_left_out_until_they_change()
    {
        var broken = Destination(1, headers: new() { ["x-key"] = "one" });
        var history = TelemetryExporterHistory.None with
        {
            LeftOut = new Dictionary<string, string> { [Id(1)] = Create(broken).Entries[Id(1)].Fingerprint() },
        };

        var same = TelemetryExporterConfiguration.Create([broken, Destination(2)], [], Storage, history);
        Assert.Equal(
            [new RejectedTelemetryDestination(Id(1), TelemetryDestinationProblem.StopsExporter)],
            same.Rejected);
        Assert.Equal([Id(2)], same.Entries.Keys);

        var changed = Destination(1, headers: new() { ["x-key"] = "two" });
        Assert.Empty(TelemetryExporterConfiguration.Create([changed], [], Storage, history).Rejected);
    }

    [Fact]
    public void Text_of_a_configuration_shows_no_credentials()
    {
        var configuration = Create(Destination(1, headers: new() { ["x-key"] = "secret-value" }));

        Assert.Contains("secret-value", configuration.Files["destinations-0.json"], StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", configuration.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", configuration.Entries[Id(1)].ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    ///     A destination can resolve or redirect to the exporter's own pod, where no network policy applies. Before another
    ///     listener joins this list, make sure that a tenant can send it anything.
    /// </summary>
    [Fact]
    public void The_exporter_listens_only_where_a_destination_of_a_tenant_may_call_it()
    {
        var file = Read(Create(Destination(1)), "base.json");

        Assert.Equal(["file_storage", "health_check"], file["extensions"]!.AsObject().Select(item => item.Key).Order());
        // The second one does not listen. It asks the exporter itself.
        Assert.Equal(["otlp", "prometheus/self"], file["receivers"]!.AsObject().Select(item => item.Key));
        Assert.Equal(
            "127.0.0.1:8888",
            file["receivers"]!["prometheus/self"]!["config"]!["scrape_configs"]![0]!["static_configs"]![0]!["targets"]!
                [0]!.GetValue<string>());
        var protocol = Assert.Single(file["receivers"]!["otlp"]!["protocols"]!.AsObject()).Value!;
        Assert.NotNull(protocol["tls"]!["client_ca_file"]);
        Assert.Equal(["logs", "metrics"], file["service"]!["telemetry"]!.AsObject().Select(item => item.Key).Order());
        Assert.Single(file["service"]!["telemetry"]!["metrics"]!["readers"]!.AsArray());
    }

    [Fact]
    public void Identifiers_that_are_not_canonical_are_refused()
    {
        var resources = new TelemetryExporterResources(["a|.*"], [], []);

        Assert.Throws<ArgumentException>(() => Create(Destination(1, resources)));
    }

    [Fact]
    public void Pods_read_exactly_the_secrets_of_their_revision()
    {
        var configuration = Create(Destination(1));
        var secrets = TelemetryExporterManifest.BuildConfiguration(Settings, 7, configuration);
        var pod = TelemetryExporterManifest.BuildStatefulSet(Settings, 7, configuration).Spec.Template.Spec;

        Assert.All(secrets, secret => Assert.True(secret.Immutable));
        var mounted = pod.Volumes
            .Single(volume => volume.Name == "config")
            .Projected
            .Sources
            .Select(source => source.Secret.Name)
            .Append(pod.Volumes.Single(volume => volume.Name == "queue-list").Secret.SecretName);
        Assert.Equal(secrets.Select(secret => secret.Metadata.Name).Order(), mounted.Order());
        Assert.All(mounted, name => Assert.Contains("-r7-", name, StringComparison.Ordinal));
        Assert.Equal(
            configuration.Files
                .Keys
                .Order(StringComparer.Ordinal)
                .Select(file => $"--config=/etc/vpole-telemetry/config/{file}"),
            pod.Containers.Single().Args);
        Assert.Equal(
            $"exporter_otlp_http_{Id(1)}_logs\n",
            Encoding.UTF8.GetString(
                secrets.Single(secret => secret.Data.ContainsKey("queues.txt")).Data["queues.txt"]));
    }

    [Fact]
    public void The_second_pod_stays_until_the_senders_know_the_first_new_one()
    {
        var spec = TelemetryExporterManifest.BuildStatefulSet(Settings, 1, Create()).Spec;

        // gRPC asks DNS again after 30 seconds at the earliest, and DNS servers of clusters keep an answer for 5.
        Assert.InRange(spec.MinReadySeconds!.Value, 40, 60);
        // Both pods start together the first time, and a pod that never becomes ready can be repaired.
        Assert.Equal((2, "Parallel"), (spec.Replicas, spec.PodManagementPolicy));
    }

    [Theory]
    [InlineData(0, "512Mi")]
    [InlineData(10, "632Mi")]
    [InlineData(500, "4Gi")]
    public void Memory_grows_with_the_queues_that_a_silent_destination_can_fill(int destinations, string expected)
    {
        var configuration = Create([.. Enumerable.Range(1, destinations).Select(index => Destination(index))]);

        var pod = TelemetryExporterManifest.BuildStatefulSet(Settings, 1, configuration).Spec.Template.Spec;

        Assert.Equal(expected, pod.Containers.Single().Resources.Limits["memory"].ToString());
    }

    [Fact]
    public void The_exporter_has_no_kubernetes_identity_and_runs_restricted()
    {
        var pod = TelemetryExporterManifest.BuildStatefulSet(Settings, 1, Create()).Spec.Template.Spec;

        Assert.False(pod.AutomountServiceAccountToken);
        Assert.Null(pod.ServiceAccountName);
        Assert.True(pod.SecurityContext.RunAsNonRoot);
        Assert.Equal(TelemetryExporterManifest.NetworkContainer, pod.InitContainers[^1].Name);
        Assert.All(
            pod.InitContainers.Concat(pod.Containers),
            container =>
            {
                Assert.False(container.SecurityContext.AllowPrivilegeEscalation);
                Assert.True(container.SecurityContext.ReadOnlyRootFilesystem);
                Assert.Equal(["ALL"], container.SecurityContext.Capabilities.Drop);
                Assert.Contains("@sha256:", container.Image, StringComparison.Ordinal);
            });
    }

    private static TelemetryExporterConfiguration Create(params TelemetryExporterDestination[] destinations) =>
        TelemetryExporterConfiguration.Create(destinations, [], Storage, TelemetryExporterHistory.None);

    private static long QueueSize(TelemetryExporterConfiguration configuration, string id) =>
        (long)Read(configuration, "destinations-0.json")["exporters"]![$"otlp_http/{id}"]!["sending_queue"]![
            "queue_size"]!;

    private static TelemetryExporterDestination CustomCa(int id, string? certificate)
    {
        var destination = Destination(id);
        return destination with
        {
            Connection = destination.Connection with { TlsMode = TelemetryDestinationTlsMode.CustomCa },
            Credentials = destination.Credentials! with { CertificateAuthority = certificate },
        };
    }

    private static TelemetryExporterDestination Destination(
        int id,
        TelemetryExporterResources? resources = null,
        string endpoint = "https://otlp.example.com",
        TelemetryDestinationProtocol protocol = TelemetryDestinationProtocol.HttpProtobuf,
        Dictionary<string, string>? headers = null) => new(
        Id(id),
        new ExternalTelemetryConnection(
            endpoint,
            protocol,
            TelemetryDestinationTlsMode.SystemTrust,
            [.. (headers ?? []).Keys]),
        new TelemetryDestinationCredentials(1, (headers ?? []).ToImmutableDictionary(), null),
        resources ?? new TelemetryExporterResources([Id(100_000 + id)], [], []));

    private static TelemetryExporterDestination Default(int id, bool inUse) => Destination(id, new([], [], [])) with
    {
        Groups = new TelemetryExporterGroups(Id(900), [Id(20 + id)], [], [], inUse ? [Id(20 + id)] : []),
    };

    private static (string Condition, string Pipeline)[] Table(
        TelemetryExporterConfiguration configuration,
        string signal) =>
    [
        .. Read(configuration, $"{signal}.json")["connectors"]![$"routing/{signal}"]!["table"]!.AsArray()
            .Select(route => ((string)route!["condition"]!, (string)route["pipelines"]!.AsArray().Single()!)),
    ];

    private static JsonNode Read(TelemetryExporterConfiguration configuration, string file) =>
        JsonNode.Parse(configuration.Files[file])!;

    private static JsonNode Exporter(
        TelemetryExporterConfiguration configuration,
        string type,
        int id) => Read(configuration, "destinations-0.json")["exporters"]![$"{type}/{Id(id)}"]!;

    private static string Certificate(ECCurve curve, bool negativeSerial = false)
    {
        byte[] serial = [0x11, 0x22, 0x33, 0x44, 0x55];
        using var key = ECDsa.Create(curve);
        var name = new X500DistinguishedName("CN=authority");
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var certificate = request.Create(
            name,
            X509SignatureGenerator.CreateForECDsa(key),
            DateTimeOffset.UnixEpoch.AddYears(50),
            DateTimeOffset.UnixEpoch.AddYears(80),
            serial);
        var encoded = certificate.RawData;
        // .NET writes only positive numbers.
        if (negativeSerial)
            encoded[encoded.AsSpan().IndexOf(serial)] |= 0x80;
        return PemEncoding.WriteString("CERTIFICATE", encoded);
    }

    private static string Id(int value) => value.ToString("x24", System.Globalization.CultureInfo.InvariantCulture);
}
