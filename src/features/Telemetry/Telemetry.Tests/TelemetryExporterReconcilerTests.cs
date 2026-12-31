// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Runtime;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Features.Telemetry.Tests;

public sealed class TelemetryExporterReconcilerTests
{
    private const string Exporter = "vpole-telemetry-export";
    private const string Collector = "vpole-telemetry";
    private const string Name = TelemetryExporterManifest.Name;

    private readonly Clock clock = new();
    private readonly FakeKubernetesApi cluster;
    private List<TelemetryRoute> routes = [];
    private List<string> ownChoices = [];
    private NetworkPolicyReadiness readiness = NetworkPolicyReadiness.EnforcementAttested;
    private bool installed = true;
    private bool connected = true;
    private bool enabled = true;

    public TelemetryExporterReconcilerTests()
    {
        cluster = new FakeKubernetesApi(clock).AddNamespace(Collector);
        SeedChart(TelemetryCollectorInspection.ChartVersion, "test-pole", ready: 3);
    }

    [Fact]
    public async Task The_first_turn_closes_the_network_before_it_starts_the_exporter()
    {
        routes = [Route(1, "one")];

        Assert.Equal(new TelemetryExporterPassResult(true, false), await RunAsync());

        var writes = cluster.Requests
            .Where(request => request.Verb == "create")
            .Select(request => request.Resource)
            .ToList();
        Assert.True(writes.IndexOf("networkpolicies") < writes.IndexOf("statefulsets"));
        Assert.Equal(
            "restricted",
            cluster.Get<V1Namespace>(null, Exporter)!.Metadata.Labels["pod-security.kubernetes.io/enforce"]);
        var statefulSet = StatefulSet();
        Assert.Equal(2, statefulSet.Spec.Replicas);
        Assert.Equal("Delete", statefulSet.Spec.PersistentVolumeClaimRetentionPolicy.WhenDeleted);
        Assert.All(
            Mounted(statefulSet).Append(TelemetryExporterManifest.TlsSecretName),
            secret => Assert.NotNull(cluster.Get<V1Secret>(Exporter, secret)));
        foreach (var name in (string[])["vpole-telemetry-agent-tls", "vpole-telemetry-receiver-tls"])
            Assert.Equal(["ca.crt", "tls.crt", "tls.key"], cluster.Get<V1Secret>(Collector, name)!.Data.Keys.Order());
    }

    [Fact]
    public async Task Equal_routes_change_nothing()
    {
        routes = [Route(1, "one"), Route(2, "two")];
        await RollOutAsync();
        await RunAsync();
        var writes = Writes();

        routes.Reverse();
        Assert.Equal(new TelemetryExporterPassResult(false, true), await RunAsync());

        Assert.Equal(writes, Writes());
    }

    /// <summary>Also with the same destination: only its resources and groups have changed.</summary>
    [Fact]
    public async Task A_choice_and_a_removed_default_reach_the_exporter_with_the_next_revision()
    {
        var chosen = Route(1, "one");
        routes = [chosen with { LogGroupIds = [Id(4_000)] }];
        await RollOutAsync();
        Assert.True(Mentions(Id(4_000)));

        ownChoices = [Id(20_000)];
        await RunAsync();
        Assert.Equal(2, Revision());
        Assert.True(Mentions(Id(20_000)));
        CompleteRollout();
        await RunAsync(mayReplace: false);

        routes = [chosen];
        ownChoices = [];
        await RunAsync();
        Assert.Equal(3, Revision());
        CompleteRollout();
        await RunAsync(mayReplace: false);
        Assert.False(Mentions(Id(4_000)));
        return;

        bool Mentions(string id) => cluster.List<V1Secret>()
            .SelectMany(secret => secret.Data.Values)
            .Any(data => Encoding.UTF8.GetString(data).Contains(id, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_change_waits_while_the_turn_may_only_observe()
    {
        routes = [Route(1, "one")];
        await RollOutAsync();

        routes = [Route(1, "changed")];
        Assert.Equal(new TelemetryExporterPassResult(false, true), await RunAsync(mayReplace: false));
        Assert.Equal(1, Revision());
        await RunAsync();
        Assert.Equal(2, Revision());
    }

    [Fact]
    public async Task Old_configuration_stays_until_the_last_pod_is_replaced()
    {
        routes = [Route(1, "one")];
        await RollOutAsync();
        routes = [Route(1, "two")];
        await RunAsync();
        Assert.Equal([1L, 2], ConfigurationRevisions());

        Assert.False((await RunAsync(mayReplace: false)).Settled);
        Assert.Equal([1L, 2], ConfigurationRevisions());

        CompleteRollout();
        Assert.True((await RunAsync(mayReplace: false)).Settled);
        Assert.Equal([2L], ConfigurationRevisions());
        Assert.False(Knows("one"));
    }

    [Fact]
    public async Task A_revision_ends_when_the_senders_can_know_the_last_pod()
    {
        routes = [Route(1, "one")];
        await RollOutAsync();
        routes = [Route(1, "two")];
        await RunAsync();

        // The last pod is ready, but not for long enough.
        CompleteRollout(available: 1);
        Assert.False((await RunAsync(mayReplace: false)).Settled);
        Assert.Equal([1L, 2], ConfigurationRevisions());
        Assert.DoesNotContain(TelemetryCollectorProblem.ExporterNotReady, (await InspectAsync()).Problems);
        clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(TelemetryCollectorProblem.ExporterNotReady, (await InspectAsync()).Problems);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Contains(TelemetryCollectorProblem.ExporterNotReady, (await InspectAsync()).Problems);

        CompleteRollout();
        Assert.True((await RunAsync(mayReplace: false)).Settled);
        Assert.Equal([2L], ConfigurationRevisions());
        Assert.DoesNotContain(TelemetryCollectorProblem.ExporterNotReady, (await InspectAsync()).Problems);
    }

    [Fact]
    public async Task A_pod_that_is_not_ready_is_a_problem_at_once()
    {
        routes = [Route(1, "one")];
        await RollOutAsync();

        CompleteRollout(ready: 1, available: 1);

        Assert.Contains(TelemetryCollectorProblem.ExporterNotReady, (await InspectAsync()).Problems);
    }

    [Fact]
    public async Task A_revocation_does_not_wait_for_the_end_of_the_last_revision()
    {
        routes = [Route(1, "revoked-value"), Route(2, "two")];
        await RunAsync();
        CompleteRollout(available: 1);
        routes = [Route(2, "two")];

        Assert.True((await RunAsync()).RolledOut);

        Assert.Equal([2L], ConfigurationRevisions());
        Assert.False(Knows("revoked-value"));
    }

    [Fact]
    public async Task A_revoked_credential_leaves_the_cluster_at_once_with_its_queue()
    {
        routes = [Route(1, "revoked-value"), Route(2, "two")];
        await RollOutAsync();
        Assert.True(Knows("revoked-value"));
        foreach (var pod in (string[])["old", "new"])
            SeedPod(pod, pod);

        routes = [Route(1, new TelemetryDestinationCredentialsDenied()), Route(2, "two")];
        await RunAsync();

        Assert.False(Knows("revoked-value"));
        Assert.DoesNotContain(Id(1), Queues(), StringComparison.Ordinal);
        Assert.Contains(Id(2), Queues(), StringComparison.Ordinal);

        // An old pod that cannot be replaced still has the value in its memory.
        cluster.Modify<V1StatefulSet>(
            Exporter,
            Name,
            item => item.Status = new V1StatefulSetStatus
            {
                Replicas = 2, UpdateRevision = "new",
            });
        clock.Advance(TimeSpan.FromMinutes(4));
        await RunAsync(mayReplace: false);
        Assert.NotNull(cluster.Get<V1Pod>(Exporter, "old"));
        clock.Advance(TimeSpan.FromMinutes(1));
        await RunAsync(mayReplace: false);
        Assert.Null(cluster.Get<V1Pod>(Exporter, "old"));
        Assert.NotNull(cluster.Get<V1Pod>(Exporter, "new"));
    }

    [Fact]
    public async Task The_state_tells_since_which_revision_the_settings_are_the_same_and_who_was_denied()
    {
        routes = [Route(1, "one"), Route(2, "two")];
        await RollOutAsync();
        routes = [Route(1, "one"), Route(2, "changed")];
        clock.Advance(TimeSpan.FromMinutes(5));
        await RollOutAsync();
        Assert.Equal([(Id(1), 1), (Id(2), 2)], SettingsSince());
        Assert.Empty(State().Denied);
        Assert.All(
            State().Applied.Values,
            applied => Assert.Equal(new TelemetryDestinationSignals(true, false, false), applied.Signals));

        routes = [Route(1, "one"), Route(2, new TelemetryDestinationCredentialsDenied())];
        clock.Advance(TimeSpan.FromMinutes(5));
        await RollOutAsync();
        Assert.Equal([(Id(1), 1)], SettingsSince());
        Assert.Equal([Id(2)], State().Denied);

        // The same credentials again are a new beginning.
        routes = [Route(1, "one"), Route(2, "changed")];
        clock.Advance(TimeSpan.FromMinutes(5));
        await RollOutAsync();
        Assert.Equal([(Id(1), 1), (Id(2), 4)], SettingsSince());
        Assert.Empty(State().Denied);

        IEnumerable<(string, long)> SettingsSince() =>
            State().Applied.Select(applied => (applied.Key, applied.Value.SettingsSince));
    }

    [Fact]
    public async Task Values_stay_while_encryption_is_unavailable_unless_the_destination_has_changed()
    {
        routes = [Route(1, "one"), Route(2, "two")];
        await RollOutAsync();

        routes =
        [
            Route(1, new TelemetryDestinationCredentialsUnavailable()),
            Route(2, new TelemetryDestinationCredentialsUnavailable(), revision: 2),
            Route(3, "three"),
        ];
        await RollOutAsync();

        Assert.True(Knows("one"));
        Assert.False(Knows("two"));
        Assert.True(Knows("three"));
        // Its data waits for the credentials.
        Assert.Contains(Id(2), Queues(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_destination_that_stops_the_exporter_is_left_out_and_others_get_their_change()
    {
        routes = [Route(1, "one"), Route(2, "two")];
        await RollOutAsync();
        routes = [Route(1, "one"), Route(2, "changed"), Route(3, "broken"), Route(4, "four")];
        await RunAsync();
        // The name of destination 1 comes from the address of a tenant. Its settings have worked before.
        SeedPod("pod", "new", $"Error: otlp_http/{Id(3)} at https://example.com/otlp_http/{Id(1)}");
        cluster.Modify<V1StatefulSet>(
            Exporter,
            Name,
            item => item.Status = new V1StatefulSetStatus
            {
                Replicas = 2, UpdateRevision = "new",
            });

        await RunAsync(mayReplace: false);
        Assert.Equal(2, Revision());
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True((await RunAsync(mayReplace: false)).RolledOut);

        Assert.Equal(3, Revision());
        Assert.Equal([1L, 2, 3], ConfigurationRevisions());
        CompleteRollout();
        await RunAsync();
        Assert.True(Knows("one"));
        Assert.True(Knows("changed"));
        Assert.True(Knows("four"));
        Assert.False(Knows("broken"));

        routes[2] = Route(3, "repaired");
        await RunAsync();
        Assert.True(Knows("repaired"));
    }

    [Theory]
    [InlineData("OOMKilled", 5)]
    [InlineData("Error", 1)]
    public async Task Too_little_memory_or_one_restart_accuses_no_destination(string reason, int restarts)
    {
        routes = [Route(1, "one")];
        await RunAsync();
        SeedPod("pod", "new", $"Error: otlp_http/{Id(1)}", reason, restarts);
        cluster.Modify<V1StatefulSet>(
            Exporter,
            Name,
            item => item.Status = new V1StatefulSetStatus
            {
                Replicas = 2, UpdateRevision = "new",
            });
        clock.Advance(TimeSpan.FromMinutes(10));

        await RunAsync();

        Assert.Equal(1, Revision());
        Assert.True(Knows("one"));
    }

    [Fact]
    public async Task The_second_pod_of_a_rollout_gets_its_time_to_start_too()
    {
        routes = [Route(1, "one")];
        await RunAsync();
        cluster.Modify<V1StatefulSet>(
            Exporter,
            Name,
            item => item.Status = new V1StatefulSetStatus { Replicas = 2, UpdateRevision = "new" });
        clock.Advance(TimeSpan.FromMinutes(1));
        SeedPod("second", "new", $"Error: otlp_http/{Id(1)}", created: clock.GetUtcNow());

        clock.Advance(TimeSpan.FromSeconds(119));
        await RunAsync(mayReplace: false);
        Assert.Equal(1, Revision());
        clock.Advance(TimeSpan.FromSeconds(1));
        await RunAsync(mayReplace: false);

        Assert.Equal(2, Revision());
        Assert.True(State().LeftOut.ContainsKey(Id(1)));
    }

    [Theory]
    [InlineData(NetworkPolicyReadiness.EnforcementRequired, true)]
    [InlineData(NetworkPolicyReadiness.IsolationNotEnforced, true)]
    [InlineData(NetworkPolicyReadiness.EnforcementAttested, false)]
    public async Task The_exporter_runs_only_with_enforced_policies_and_an_installed_collector(
        NetworkPolicyReadiness current,
        bool source)
    {
        routes = [Route(1, "one")];
        (readiness, installed) = (current, source);
        await RunAsync();
        Assert.Null(cluster.Get<V1Namespace>(null, Exporter));

        (readiness, installed) = (NetworkPolicyReadiness.EnforcementAttested, true);
        await RollOutAsync();
        Assert.True(Knows("one"));

        (readiness, installed) = (current, source);
        await RunAsync();
        Assert.Equal(0, StatefulSet().Spec.Replicas);
        Assert.False(Knows("one"));

        (readiness, installed) = (NetworkPolicyReadiness.EnforcementAttested, true);
        await RunAsync();
        Assert.Equal(2, StatefulSet().Spec.Replicas);
        Assert.Equal(2, Revision());
        Assert.True(Knows("one"));
    }

    [Fact]
    public async Task A_namespace_of_somebody_else_is_not_used()
    {
        cluster.AddNamespace(Exporter);
        routes = [Route(1, "one")];

        await Assert.ThrowsAsync<TelemetryExporterOwnershipException>(() => RunAsync());

        Assert.Empty(cluster.List<V1Secret>());
        Assert.Empty(cluster.List<V1StatefulSet>());
    }

    [Fact]
    public async Task Only_one_of_two_servers_can_start_a_revision()
    {
        routes = [Route(1, "one")];
        await RollOutAsync();
        routes = [Route(1, "two")];
        var gate = cluster.Gate(request => request.Verb == "update" && request.Name == $"{Name}-state");
        var slow = RunAsync();
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        await RunAsync();
        gate.Release();

        var conflict = await Assert.ThrowsAsync<HttpOperationException>(() => slow);

        Assert.Equal(HttpStatusCode.Conflict, conflict.Response.StatusCode);
        Assert.Equal(2, Revision());
    }

    [Fact]
    public async Task An_interrupted_turn_deletes_a_revoked_value_later()
    {
        routes = [Route(1, "revoked-value"), Route(2, "two")];
        await RollOutAsync();
        routes = [Route(1, new TelemetryDestinationCredentialsDenied()), Route(2, "two")];
        cluster.Fail(
            request => request is { Verb: "update", Resource: "statefulsets" },
            HttpStatusCode.InternalServerError);
        await Assert.ThrowsAsync<HttpOperationException>(() => RunAsync());

        await RunAsync(mayReplace: false);

        Assert.False(Knows("revoked-value"));
        await RunAsync();
        Assert.Equal(2, Revision());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_value_that_only_an_older_revision_knows_is_revoked_too(bool removed)
    {
        routes = [Route(1, "revoked-value"), Route(2, "two")];
        await RollOutAsync();
        SeedPod("old", "old");
        // The next revision does not contain the destination, and it does not become ready.
        routes = [Route(1, "bad\n"), Route(2, "two")];
        await RunAsync();
        cluster.Modify<V1StatefulSet>(
            Exporter,
            Name,
            item => item.Status = new V1StatefulSetStatus { Replicas = 2, UpdateRevision = "new" });
        Assert.True(Knows("revoked-value"));

        routes = removed ? [Route(2, "two")] : [Route(1, new TelemetryDestinationCredentialsDenied()), Route(2, "two")];
        clock.Advance(TimeSpan.FromMinutes(1));
        await RunAsync();
        Assert.False(Knows("revoked-value"));
        clock.Advance(TimeSpan.FromMinutes(5));
        await RunAsync(mayReplace: false);
        Assert.Null(cluster.Get<V1Pod>(Exporter, "old"));
    }

    [Fact]
    public async Task An_interrupted_turn_is_completed_with_the_same_revision()
    {
        routes = [Route(1, "one")];
        cluster.Fail(
            request => request is { Verb: "create", Resource: "statefulsets" },
            HttpStatusCode.InternalServerError);
        await Assert.ThrowsAsync<HttpOperationException>(() => RunAsync());

        await RunAsync();
        Assert.Equal(1, Revision());

        // Somebody deletes the state: the number of a revision is not used again.
        cluster.Delete<V1Secret>(Exporter, $"{Name}-state");
        routes = [Route(1, "two")];
        await RunAsync();
        Assert.Equal(2, Revision());
    }

    [Fact]
    public async Task A_state_of_another_version_does_not_stop_the_exporter()
    {
        routes = [Route(1, "one")];
        await RollOutAsync();
        cluster.Modify<V1Secret>(
            Exporter,
            $"{Name}-state",
            secret =>
            {
                var state = JsonNode.Parse(secret.Data["state.json"])!.AsObject();
                Assert.True(state.Remove("Denied"));
                secret.Data["state.json"] = Encoding.UTF8.GetBytes(state.ToJsonString());
            });

        clock.Advance(TimeSpan.FromMinutes(5));
        await RollOutAsync();

        Assert.Equal(2, Revision());
        Assert.Equal([Id(1)], State().Applied.Keys);
        Assert.Empty(State().Denied);
    }

    [Fact]
    public async Task A_lost_state_does_not_keep_a_revoked_value()
    {
        routes = [Route(1, "revoked-value"), Route(2, "two")];
        await RollOutAsync();
        SeedPod("old", "old");
        cluster.Modify<V1StatefulSet>(
            Exporter,
            Name,
            item => item.Status = new V1StatefulSetStatus { Replicas = 2, UpdateRevision = "new" });
        cluster.Modify<V1Secret>(Exporter, $"{Name}-state", secret => secret.Data["state.json"] = "{}"u8.ToArray());

        routes = [Route(1, new TelemetryDestinationCredentialsDenied()), Route(2, "two")];
        clock.Advance(TimeSpan.FromMinutes(1));
        await RunAsync();

        Assert.False(Knows("revoked-value"));
        clock.Advance(TimeSpan.FromMinutes(5));
        await RunAsync(mayReplace: false);
        Assert.Null(cluster.Get<V1Pod>(Exporter, "old"));
    }

    [Fact]
    public async Task Certificates_are_renewed_before_they_expire_and_the_authority_stays()
    {
        await RollOutAsync();
        var before = Certificate();
        clock.Advance(TimeSpan.FromDays(59));
        await RunAsync(mayReplace: false);
        Assert.Equal(before, Certificate());

        clock.Advance(TimeSpan.FromDays(2));
        await RunAsync(mayReplace: false);

        var after = Certificate();
        Assert.NotEqual(before.Certificate, after.Certificate);
        Assert.Equal(before.Authority, after.Authority);
        Assert.Equal(1, Revision());

        (string Certificate, string Authority) Certificate()
        {
            var data = cluster.Get<V1Secret>(Collector, "vpole-telemetry-agent-tls")!.Data;
            return (Encoding.ASCII.GetString(data["tls.crt"]), Encoding.ASCII.GetString(data["ca.crt"]));
        }
    }

    [Fact]
    public async Task A_certificate_of_somebody_else_stays()
    {
        cluster.Seed(
            new V1Secret
            {
                Metadata = new V1ObjectMeta { Name = "vpole-telemetry-agent-tls", NamespaceProperty = Collector },
                Data = new Dictionary<string, byte[]> { ["tls.crt"] = [1] },
            });

        await RunAsync();

        Assert.Equal([1], cluster.Get<V1Secret>(Collector, "vpole-telemetry-agent-tls")!.Data["tls.crt"]);
        Assert.NotNull(cluster.Get<V1StatefulSet>(Exporter, Name));
    }

    [Fact]
    public async Task Without_a_cluster_nothing_happens_until_one_is_connected()
    {
        routes = [Route(1, "one")];
        connected = false;

        // Settled: the next look is in minutes, unless a cluster is connected before.
        Assert.Equal(new TelemetryExporterPassResult(false, true), await RunAsync());
        var status = await InspectAsync();
        Assert.Equal([TelemetryCollectorProblem.ClusterNotConfigured], status.Problems);
        Assert.Equal(TelemetryCollectorInspection.ChartVersion, status.ExpectedChartVersion);
        Assert.Empty(cluster.Requests);

        connected = true;
        Assert.Equal(new TelemetryExporterPassResult(true, false), await RunAsync());
        Assert.Equal(2, StatefulSet().Spec.Replicas);

        enabled = false;
        await RunAsync();
        Assert.Equal(0, StatefulSet().Spec.Replicas);
        Assert.Equal(TelemetryCollectorProblem.ClusterDisabled, (await InspectAsync()).Problems[0]);
    }

    [Fact]
    public async Task A_network_source_without_the_chart_starts_nothing()
    {
        DeleteChart();
        routes = [Route(1, "one")];

        Assert.Equal(new TelemetryExporterPassResult(false, true), await RunAsync());

        Assert.DoesNotContain(cluster.Requests, request => request.Verb is not ("get" or "list"));
        Assert.Null(cluster.Get<V1Secret>(Collector, "vpole-telemetry-agent-tls"));
    }

    [Theory]
    [InlineData("daemonsets")]
    [InlineData("deployments")]
    public async Task Only_a_chart_that_is_gone_stops_the_exporter(string part)
    {
        routes = [Route(1, "one")];
        await RollOutAsync();

        cluster.Fail(request => request.Resource == part, HttpStatusCode.ServiceUnavailable);
        await Assert.ThrowsAsync<HttpOperationException>(() => RunAsync());
        Assert.Equal(2, StatefulSet().Spec.Replicas);
        Assert.True(Knows("one"));

        if (part == "daemonsets")
            cluster.Delete<V1DaemonSet>(Collector, "agent");
        else
            cluster.Delete<V1Deployment>(Collector, "receiver");
        Assert.Equal(new TelemetryExporterPassResult(false, true), await RunAsync());
        Assert.Equal(0, StatefulSet().Spec.Replicas);
        Assert.False(Knows("one"));

        // The release comes back.
        if (part == "daemonsets")
            cluster.Delete<V1Deployment>(Collector, "receiver");
        else
            cluster.Delete<V1DaemonSet>(Collector, "agent");
        SeedChart(TelemetryCollectorInspection.ChartVersion, "test-pole", ready: 0);
        await RunAsync();
        Assert.Equal((2, 2L), (StatefulSet().Spec.Replicas, Revision()));
    }

    [Fact]
    public async Task The_installation_check_names_every_missing_step()
    {
        DeleteChart();
        (readiness, installed) = (NetworkPolicyReadiness.EnforcementRequired, false);
        Assert.Equal(
            [
                TelemetryCollectorProblem.NetworkSourceMissing, TelemetryCollectorProblem.NetworkDestinationMissing,
                TelemetryCollectorProblem.NetworkPolicyNotEnforced, TelemetryCollectorProblem.ExporterNotStarted,
            ],
            (await InspectAsync()).Problems);

        (readiness, installed) = (NetworkPolicyReadiness.EnforcementAttested, true);
        Assert.Equal(
            [TelemetryCollectorProblem.ChartNotInstalled, TelemetryCollectorProblem.ExporterNotStarted],
            (await InspectAsync()).Problems);

        SeedChart("0.0.1", "other-pole", ready: 1);
        var before = await InspectAsync();
        Assert.Equal(
            [
                TelemetryCollectorProblem.ChartVersionDiffers, TelemetryCollectorProblem.NamespacePrefixDiffers,
                TelemetryCollectorProblem.CertificatesMissing, TelemetryCollectorProblem.AgentNotReady,
                TelemetryCollectorProblem.ReceiverNotReady, TelemetryCollectorProblem.ExporterNotStarted,
            ],
            before.Problems);
        Assert.Equal(("0.0.1", new TelemetryCollectorPods(3, 1)), (before.ChartVersion, before.Agent));
        Assert.Null(before.Exporter);

        DeleteChart();
        SeedChart(TelemetryCollectorInspection.ChartVersion, "test-pole", ready: 3);
        routes = [Route(1, "one"), Route(2, "line\n")];
        await RunAsync();
        Assert.Equal(
            [TelemetryCollectorProblem.ExporterNotReady, TelemetryCollectorProblem.DestinationsLeftOut],
            (await InspectAsync()).Problems);
        await RollOutAsync();
        var after = await InspectAsync();
        Assert.Equal([TelemetryCollectorProblem.DestinationsLeftOut], after.Problems);
        Assert.Equal(new TelemetryCollectorPods(2, 2), after.Exporter!.Pods);
        Assert.Equal(1, after.Exporter.Destinations);
        Assert.Equal(
            [new TelemetryDestinationsLeftOut(TelemetryDestinationProblem.HeaderValue, 1)],
            after.Exporter.LeftOut);

        routes = [Route(1, "one")];
        await RollOutAsync();
        Assert.Empty((await InspectAsync()).Problems);

        cluster.Seed(
            new V1Pod
            {
                Metadata = new V1ObjectMeta
                {
                    Name = "waiting",
                    NamespaceProperty = Exporter,
                    Labels = new Dictionary<string, string>(TelemetryExporterManifest.Labels),
                },
                Spec = new V1PodSpec { Containers = [new V1Container { Name = "collector" }] },
                Status = new V1PodStatus
                {
                    InitContainerStatuses =
                    [
                        new V1ContainerStatus
                        {
                            Name = TelemetryExporterManifest.NetworkContainer,
                            Image = "",
                            ImageID = "",
                            State = new V1ContainerState
                            {
                                Running = new V1ContainerStateRunning { StartedAt = clock.GetUtcNow().UtcDateTime },
                            },
                        },
                    ],
                },
            });
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Empty((await InspectAsync()).Problems);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([TelemetryCollectorProblem.ExporterNetworkOpen], (await InspectAsync()).Problems);

        cluster.Disconnect();
        Assert.Equal([TelemetryCollectorProblem.ClusterUnavailable], (await InspectAsync()).Problems);
    }

    private async Task<TelemetryCollectorStatus> InspectAsync()
    {
        using var client = cluster.CreateClient();
        return await new TelemetryCollectorInspection(
            _ => Task.FromResult(DefaultTarget()),
            new Clients(client),
            Options.Create(new TelemetryExporterOptions()),
            () => "test-pole",
            clock).InspectAsync(default);
    }

    private void DeleteChart()
    {
        cluster.Delete<V1DaemonSet>(Collector, "agent");
        cluster.Delete<V1Deployment>(Collector, "receiver");
    }

    private void SeedChart(
        string version,
        string prefix,
        int ready)
    {
        var labels = new Dictionary<string, string> { ["app.kubernetes.io/name"] = "vpole-telemetry" };
        cluster.Seed(
            new V1DaemonSet
            {
                Metadata = new V1ObjectMeta
                {
                    Name = "agent",
                    NamespaceProperty = Collector,
                    Labels = labels,
                    Annotations = new Dictionary<string, string>
                    {
                        [TelemetryCollectorInspection.ChartVersionKey] = version,
                        [TelemetryCollectorInspection.NamespacePrefixKey] = prefix,
                    },
                },
                Spec = new V1DaemonSetSpec
                {
                    Selector = new V1LabelSelector { MatchLabels = labels }, Template = new V1PodTemplateSpec(),
                },
                Status = new V1DaemonSetStatus { DesiredNumberScheduled = 3, NumberReady = ready },
            });
        cluster.Seed(
            new V1Deployment
            {
                Metadata = new V1ObjectMeta { Name = "receiver", NamespaceProperty = Collector, Labels = labels },
                Spec = new V1DeploymentSpec
                {
                    Replicas = 2,
                    Selector = new V1LabelSelector { MatchLabels = labels },
                    Template = new V1PodTemplateSpec(),
                },
                Status = new V1DeploymentStatus { ReadyReplicas = Math.Min(ready, 2) },
            });
    }

    private async Task<TelemetryExporterPassResult> RunAsync(bool mayReplace = true)
    {
        using var client = cluster.CreateClient();
        var reconciler = new TelemetryExporterReconciler(
            _ => Task.FromResult(DefaultTarget()),
            new Clients(client),
            _ => Task.FromResult(new TelemetryRoutes([.. routes], [.. ownChoices])),
            Options.Create(new TelemetryExporterOptions()),
            clock,
            NullLogger<TelemetryExporterReconciler>.Instance);
        return await reconciler.RunAsync(new TelemetryExporterPass(mayReplace), default);
    }

    private async Task RollOutAsync()
    {
        await RunAsync();
        CompleteRollout();
        Assert.True((await RunAsync(mayReplace: false)).Settled);
    }

    private void CompleteRollout(int ready = 2, int available = 2) => cluster.Modify<V1StatefulSet>(
        Exporter,
        Name,
        item => item.Status = new V1StatefulSetStatus
        {
            ObservedGeneration = item.Metadata.Generation, Replicas = 2, UpdatedReplicas = 2,
            ReadyReplicas = ready, AvailableReplicas = available,
        });

    private void SeedPod(
        string name,
        string revision,
        string? message = null,
        string reason = "Error",
        int restarts = 3,
        DateTimeOffset? created = null) => cluster.Seed(
        new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = name,
                NamespaceProperty = Exporter,
                CreationTimestamp = (created ?? DateTimeOffset.UnixEpoch).UtcDateTime,
                Labels = new Dictionary<string, string>(TelemetryExporterManifest.Labels)
                {
                    ["controller-revision-hash"] = revision,
                },
            },
            Spec = new V1PodSpec { Containers = [new V1Container { Name = "collector" }] },
            Status = message is null
                ? null
                : new V1PodStatus
                {
                    ContainerStatuses =
                    [
                        new V1ContainerStatus
                        {
                            Name = "collector",
                            Image = "",
                            ImageID = "",
                            RestartCount = restarts,
                            LastState = new V1ContainerState
                            {
                                Terminated = new V1ContainerStateTerminated
                                {
                                    ExitCode = 1, Reason = reason, Message = message,
                                },
                            },
                        },
                    ],
                },
        });

    private V1StatefulSet StatefulSet() => cluster.Get<V1StatefulSet>(Exporter, Name)!;

    private TelemetryExporterState State() => JsonSerializer.Deserialize<TelemetryExporterState>(
        cluster.Get<V1Secret>(Exporter, $"{Name}-state")!.Data["state.json"])!;

    private long Revision() => long.Parse(
        StatefulSet().Metadata.Annotations[TelemetryExporterManifest.RevisionKey],
        CultureInfo.InvariantCulture);

    private long[] ConfigurationRevisions() =>
    [
        .. cluster.List<V1Secret>(Exporter)
            .Select(secret => secret.Metadata.Labels.TryGetValue(TelemetryExporterManifest.RevisionKey, out var value)
                ? long.Parse(value, CultureInfo.InvariantCulture)
                : 0)
            .Where(revision => revision > 0)
            .Distinct()
            .Order(),
    ];

    /// <summary>Whether the value is anywhere in the cluster.</summary>
    private bool Knows(string value) => cluster.List<V1Secret>()
        .SelectMany(secret => secret.Data.Values)
        .Any(data => Encoding.UTF8.GetString(data).Contains($"\"{value}\"", StringComparison.Ordinal));

    private string Queues()
    {
        var name = StatefulSet()
            .Spec
            .Template
            .Spec
            .Volumes
            .Single(volume => volume.Name == "queue-list")
            .Secret
            .SecretName;
        return Encoding.UTF8.GetString(cluster.Get<V1Secret>(Exporter, name)!.Data["queues.txt"]);
    }

    private static IEnumerable<string> Mounted(V1StatefulSet statefulSet) => statefulSet.Spec
        .Template
        .Spec
        .Volumes
        .Single(volume => volume.Name == "config")
        .Projected
        .Sources
        .Select(source => source.Secret.Name);

    private int Writes() => cluster.Requests.Count(request => request.Verb is not ("get" or "list"));

    private static TelemetryRoute Route(int id, string token) => Route(
        id,
        new TelemetryDestinationCredentials(
            1,
            ImmutableDictionary<string, string>.Empty.Add("authorization", token),
            null));

    private static TelemetryRoute Route(
        int id,
        ReadTelemetryDestinationCredentialsOutcome credentials,
        long revision = 1) => new(
        Id(1_000),
        new TelemetryDestinationDescription(
            Id(id),
            Id(2_000),
            revision,
            new ExternalTelemetryConnection(
                "https://otlp.example.com",
                TelemetryDestinationProtocol.HttpProtobuf,
                TelemetryDestinationTlsMode.SystemTrust,
                ["authorization"])),
        credentials,
        [Id(10_000 + id)],
        [],
        [],
        [],
        [],
        [],
        true);

    private LookupDefaultDeploymentTargetOutcome DefaultTarget() => connected
        ? Target()
        : new DefaultDeploymentTargetLookupError(new DefaultDeploymentTargetNotConfigured());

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
                installed
                    ? ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty.Add(
                        "telemetry/collector",
                        new DeploymentTargetPodNetworkSourceDto(
                            Collector,
                            ImmutableDictionary<string, string>.Empty.Add("app", "agent")))
                    : ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty),
            installed
                ? new DeploymentTargetNetworkDestinationsDto(
                    ImmutableDictionary<string, DeploymentTargetNetworkDestinationDto>.Empty.Add(
                        DeploymentTargetNetworkDestinationsDto.TelemetryCollectorName,
                        new DeploymentTargetPodNetworkDestinationDto(
                            Collector,
                            ImmutableDictionary<string, string>.Empty.Add("app", "receiver"),
                            [4317, 4318])))
                : DeploymentTargetNetworkDestinationsDto.None),
        1,
        enabled,
        true,
        false,
        "Healthy",
        "cluster",
        DeploymentTargetNetworkPolicyDto.Unknown with { Readiness = readiness });

    private static string Id(int value) => value.ToString("x24", CultureInfo.InvariantCulture);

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

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan time) => now += time;
    }
}
