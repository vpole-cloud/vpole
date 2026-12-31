// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Xunit;

namespace Pole.Features.WebServices.Tests;

public sealed class WorkloadOtlpEnvironmentTests
{
    private const string Header = "x-vpole-deployment=d1";
    private const string Http = "http://receiver.telemetry.svc:4318";
    private const string Grpc = "http://receiver.telemetry.svc:4317";

    private static readonly WorkloadOtlpEnvironment Otlp = new("receiver.telemetry.svc", "d1");

    [Fact]
    public void An_application_without_settings_sends_everything_to_the_collector()
    {
        Assert.Equal(
            [
                "OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf", $"OTEL_EXPORTER_OTLP_ENDPOINT={Http}",
                $"OTEL_EXPORTER_OTLP_HEADERS={Header}",
            ],
            Add());
    }

    [Theory]
    [InlineData("", Header)]
    [InlineData(" ", Header)]
    [InlineData("a=b,c=d", Header + ",a=b,c=d")]
    // The .NET SDK does not start with a name that is there twice.
    [InlineData("x-vpole-deployment=d2", Header)]
    [InlineData("a=b, X-Vpole-Deployment =d2,c=x-vpole-deployment", Header + ",a=b,c=x-vpole-deployment")]
    // Kubernetes expands $(NAME) here, and it does not in the ConfigMap that the value comes from.
    [InlineData("a=$(HOME)$", Header + ",a=$$(HOME)$$")]
    public void Own_headers_stay_beside_the_one_of_the_deployment(string headers, string expected)
    {
        Assert.Contains($"OTEL_EXPORTER_OTLP_HEADERS={expected}", Add(("OTEL_EXPORTER_OTLP_HEADERS", headers)));
    }

    [Fact]
    public void Headers_from_a_secret_are_joined_by_kubernetes()
    {
        var headers = Reference("OTEL_EXPORTER_OTLP_HEADERS");

        var environment = Otlp.AddTo([Reference("OTHER"), headers], new Dictionary<string, string>());

        Assert.Equal(
            [
                "OTHER", "OTEL_EXPORTER_OTLP_PROTOCOL", "OTEL_EXPORTER_OTLP_ENDPOINT",
                "VPOLE_OTEL_EXPORTER_OTLP_HEADERS",
                "OTEL_EXPORTER_OTLP_HEADERS"
            ],
            environment.Select(variable => variable.Name));
        Assert.Same(headers.ValueFrom, environment[3].ValueFrom);
        Assert.Null(environment[4].ValueFrom);
        // First, because the Secret can be empty, and the .NET SDK refuses an empty first entry.
        Assert.Equal($"{Header},$(VPOLE_OTEL_EXPORTER_OTLP_HEADERS)", environment[4].Value);
    }

    [Fact]
    public void An_own_endpoint_changes_nothing()
    {
        IReadOnlyList<V1EnvVar> referenced = [Reference("OTEL_EXPORTER_OTLP_ENDPOINT")];

        Assert.Empty(
            Add(("OTEL_EXPORTER_OTLP_ENDPOINT", "https://otlp.example.com"), ("OTEL_EXPORTER_OTLP_HEADERS", "a=b")));
        Assert.Same(referenced, Otlp.AddTo(referenced, new Dictionary<string, string>()));
    }

    /// <summary>The console and the Guide name this value for a service with its own endpoint.</summary>
    [Fact]
    public void The_identity_has_the_value_of_the_header_also_with_an_own_endpoint()
    {
        var own = new Dictionary<string, string> { ["OTEL_EXPORTER_OTLP_ENDPOINT"] = Http };

        var environment = Otlp.AddTo(
            new WorkloadTelemetryIdentity("shop", "t1", "g1", "r1", "d1").ToEnvironment(own, []),
            own);

        Assert.DoesNotContain(environment, variable => variable.Name == "OTEL_EXPORTER_OTLP_HEADERS");
        var attributes = environment.Single(variable => variable.Name == "OTEL_RESOURCE_ATTRIBUTES").Value.Split(',');
        Assert.Contains($"vpole.resource_deployment.id={Header.Split('=')[1]}", attributes);
    }

    [Fact]
    public void Settings_of_one_signal_get_the_header_unless_it_has_an_own_endpoint()
    {
        var added = Add(
            ("OTEL_EXPORTER_OTLP_TRACES_HEADERS", "a=b"),
            ("OTEL_EXPORTER_OTLP_LOGS_ENDPOINT", "https://logs.example.com"),
            ("OTEL_EXPORTER_OTLP_LOGS_HEADERS", "c=d"),
            ("OTEL_EXPORTER_OTLP_LOGS_PROTOCOL", "grpc"));

        Assert.Contains($"OTEL_EXPORTER_OTLP_TRACES_HEADERS={Header},a=b", added);
        Assert.DoesNotContain(added, variable => variable.Contains("_LOGS_", StringComparison.Ordinal));
        Assert.Contains($"OTEL_EXPORTER_OTLP_ENDPOINT={Http}", added);
    }

    [Fact]
    public void A_signal_with_an_own_endpoint_keeps_the_default_protocol_of_its_sdk()
    {
        Assert.Equal(
            [
                $"OTEL_EXPORTER_OTLP_ENDPOINT={Http}", $"OTEL_EXPORTER_OTLP_HEADERS={Header}",
                "OTEL_EXPORTER_OTLP_METRICS_PROTOCOL=http/protobuf", $"OTEL_EXPORTER_OTLP_LOGS_ENDPOINT={Grpc}",
            ],
            Add(
                ("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", "http://collector.example:4317"),
                ("OTEL_EXPORTER_OTLP_LOGS_PROTOCOL", "grpc")));
        // A protocol for all signals is the choice of the user, also for this endpoint.
        Assert.DoesNotContain(
            Add(
                ("OTEL_EXPORTER_OTLP_PROTOCOL", "grpc"),
                ("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", "http://collector.example:4317")),
            variable => variable.Contains("PROTOCOL", StringComparison.Ordinal));
    }

    [Fact]
    public void The_endpoint_follows_the_protocol_of_the_application()
    {
        Assert.Equal(
            [$"OTEL_EXPORTER_OTLP_ENDPOINT={Grpc}", $"OTEL_EXPORTER_OTLP_HEADERS={Header}"],
            Add(("OTEL_EXPORTER_OTLP_PROTOCOL", "grpc")));
        Assert.Contains(
            $"OTEL_EXPORTER_OTLP_METRICS_ENDPOINT={Grpc}",
            Add(("OTEL_EXPORTER_OTLP_METRICS_PROTOCOL", "grpc")));
        Assert.Contains(
            $"OTEL_EXPORTER_OTLP_TRACES_ENDPOINT={Http}/v1/traces",
            Add(("OTEL_EXPORTER_OTLP_PROTOCOL", "grpc"), ("OTEL_EXPORTER_OTLP_TRACES_PROTOCOL", "http/json")));
    }

    private static string[] Add(params (string Name, string Value)[] literals) =>
    [
        .. Otlp.AddTo([], literals.ToDictionary(item => item.Name, item => item.Value))
            .Select(variable => $"{variable.Name}={variable.Value}"),
    ];

    private static V1EnvVar Reference(string name) => new()
    {
        Name = name,
        ValueFrom = new V1EnvVarSource { SecretKeyRef = new V1SecretKeySelector { Name = "secret", Key = name } },
    };
}
