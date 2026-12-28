// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using k8s;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Telemetry.Runtime;
using Xunit;

namespace Pole.Features.Telemetry.Tests;

public sealed class TelemetryExporterStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly string[] Destinations = [.. Enumerable.Range(1, 3).Select(index => $"{index:x24}")];

    [Fact]
    public void Without_a_name_all_new_settings_are_left_out_and_tested_again_one_by_one()
    {
        var broken = Start(TelemetryExporterState.Initial, Destinations).Break("fatal error", Now);
        Assert.Equal(Destinations, broken.LeftOut.Keys);
        Assert.All(broken.LeftOut.Values, item => Assert.False(item.Confirmed));

        // Nothing is tested before the exporter works again and some time has passed.
        Assert.Same(broken, broken.Retest(Now.AddHours(1)));
        var ready = Start(broken, []).BecomeReady();
        Assert.Same(ready, ready.Retest(Now.AddMinutes(9)));

        var first = ready.Retest(Now.AddMinutes(10));
        Assert.Equal(Destinations[1..], first.LeftOut.Keys);
        Assert.Same(first, first.Retest(Now.AddMinutes(19)));

        // The second failure alone makes it the reason, and it is not tested again.
        var again = Start(first, Destinations[..1]).Break("fatal error", Now.AddMinutes(12));
        Assert.True(again.LeftOut[Destinations[0]].Confirmed);
        Assert.False(again.LeftOut[Destinations[1]].Confirmed);
        Assert.Equal(
            Destinations[1],
            Assert.Single(
                again.LeftOut.Keys.Except(Start(again, []).BecomeReady().Retest(Now.AddDays(1)).LeftOut.Keys)));
    }

    [Theory]
    [InlineData("fatal error")]
    [InlineData("Error: open /var/lib/vpole-telemetry/exporter_otlp_http_000000000000000000000003_logs: timeout")]
    public void A_single_suspect_without_its_name_gets_another_chance(string message)
    {
        var state = Start(Start(TelemetryExporterState.Initial, Destinations[2..]).BecomeReady(), Destinations[1..]);

        var ready = Start(state.Break(message, Now), Destinations[2..]).BecomeReady();
        Assert.False(ready.LeftOut[Destinations[1]].Confirmed);

        var retested = ready.Retest(Now.AddMinutes(10));
        Assert.Empty(retested.LeftOut);
        Assert.Empty(Start(retested, Destinations[1..]).BecomeReady().LeftOut);
        Assert.True(
            Start(retested, Destinations[1..]).Break(message, Now.AddMinutes(12)).LeftOut[Destinations[1]].Confirmed);
    }

    [Fact]
    public void Settings_that_have_worked_are_never_left_out()
    {
        var ready = Start(TelemetryExporterState.Initial, Destinations).BecomeReady();

        var restarted = Start(ready, Destinations);

        var broken = restarted.Break($"Error: otlp_http/{Destinations[0]}", Now);
        Assert.Equal(restarted with { Unexplained = true }, broken);
        Assert.Same(broken, broken.Break("again", Now));
    }

    [Theory]
    [InlineData("cannot start pipelines: failed to start \"otlp_grpc/{0}\" exporter")]
    [InlineData("write /var/lib/vpole-telemetry/exporter_otlp_http_{0}_logs: no space left on device")]
    [InlineData("failed to get config:\n\n'exporters' error reading configuration for \"otlp_http/{0}\"")]
    public void Only_the_last_error_of_the_collector_names_a_destination(string message)
    {
        var text = $"info Stopping otlp_http/{Destinations[0]}\nError: " + string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            message,
            Destinations[1]);

        var broken = Start(TelemetryExporterState.Initial, Destinations).Break(text, Now);

        Assert.True(Assert.Single(broken.LeftOut).Value.Confirmed);
        Assert.Equal(Destinations[1], broken.LeftOut.Keys.Single());
    }

    [Fact]
    public void A_certificate_is_current_only_for_its_authority_names_and_time()
    {
        var authority = TelemetryCertificates.CreateAuthority(Now);
        var server = TelemetryCertificates.IssueServer(authority, "exporter", ["exporter.ns.svc"], Now);

        Assert.True(TelemetryCertificates.IsCurrent(server, authority, ["exporter.ns.svc"], Now));
        Assert.False(TelemetryCertificates.IsCurrent(server, authority, ["exporter.other.svc"], Now));
        Assert.False(TelemetryCertificates.IsCurrent(server, authority, [], Now.AddDays(60)));
        Assert.False(TelemetryCertificates.IsCurrent(server, TelemetryCertificates.CreateAuthority(Now), [], Now));
        Assert.False(TelemetryCertificates.IsCurrent(new TelemetryCertificate("", ""), authority, [], Now));
        Assert.True(TelemetryCertificates.IsUsableAuthority(authority, Now.AddYears(9)));
        Assert.False(TelemetryCertificates.IsUsableAuthority(authority, Now.AddYears(10).AddDays(-89)));
        Assert.DoesNotContain("BEGIN", server.ToString(), StringComparison.Ordinal);

        // The holder of a client certificate cannot pose as the exporter.
        using var client = X509Certificate2.CreateFromPem(
            TelemetryCertificates.IssueClient(authority, "agent", Now).Certificate);
        var usage = client.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages;
        Assert.Equal("1.3.6.1.5.5.7.3.2", Assert.Single(usage.Cast<Oid>()).Value);
    }

    [Fact]
    public void The_exporter_reaches_public_addresses_and_what_the_operator_allows()
    {
        var settings = new TelemetryExporterOptions().ToSettings();
        var configured = new DeploymentTargetNetworkDestinationsDto(
            ImmutableDictionary<string, DeploymentTargetNetworkDestinationDto>.Empty
                .Add("kubernetes-api", new DeploymentTargetCidrNetworkDestinationDto(["198.0.0.7/32"], [6443]))
                .Add(
                    "telemetry-endpoint/lab",
                    new DeploymentTargetPodNetworkDestinationDto(
                        "monitoring",
                        ImmutableDictionary<string, string>.Empty.Add("app", "otlp"),
                        [4318])));

        var policy = TelemetryExporterNetworkPolicy.Build(settings, "vpole-telemetry", configured).Spec;

        Assert.Null(policy.PodSelector.MatchLabels);
        Assert.Equal(["Ingress", "Egress"], policy.PolicyTypes);
        var ingress = Assert.Single(policy.Ingress);
        Assert.Equal(
            "vpole-telemetry",
            Assert.Single(ingress.FromProperty).NamespaceSelector.MatchLabels["kubernetes.io/metadata.name"]);
        Assert.Equal("4317", Assert.Single(ingress.Ports).Port.Value);

        Assert.Equal(3, policy.Egress.Count);
        var dns = Assert.Single(policy.Egress[0].Ports);
        Assert.Equal(("UDP", "53"), (dns.Protocol, dns.Port.Value));
        Assert.Equal("otlp", Assert.Single(policy.Egress[1].To).PodSelector.MatchLabels["app"]);
        Assert.Equal("4318", Assert.Single(policy.Egress[1].Ports).Port.Value);
        var publicAddresses = Assert.Single(policy.Egress[2].To).IpBlock;
        Assert.Equal("0.0.0.0/0", publicAddresses.Cidr);
        Assert.Contains("10.0.0.0/8", publicAddresses.Except);
        Assert.Contains("169.254.0.0/16", publicAddresses.Except);
        Assert.Contains("198.0.0.7/32", publicAddresses.Except);
        Assert.DoesNotContain("6443", KubernetesJson.Serialize(policy), StringComparison.Ordinal);
    }

    private static TelemetryExporterState Start(TelemetryExporterState state, IEnumerable<string> destinations) =>
        state.Start(
            "content",
            destinations.ToImmutableSortedDictionary(
                id => id,
                id => new AppliedTelemetryDestination(
                    1,
                    "fingerprint " + id,
                    new TelemetryDestinationSignals(true, true, true))),
            Now);
}
