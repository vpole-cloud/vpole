// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using Pole.Features.GitOps.Contracts;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Declarations;
using Pole.Features.WebServices.Domain;
using Xunit;

namespace Pole.Features.WebServices.Tests;

/// <summary>The console and Git name the same wrong field, because both use the rule of the shared command.</summary>
[Trait("Layer", "Fast")]
[Trait("Feature", "WebServices")]
public sealed class WebServiceProbeValidationTests
{
    private static readonly ProbeConfigDto Times = new(0, 10, 1, 3, 1);
    private static readonly ProbeConfigDto Http = Times with { Http = new HttpProbeDto("/", "8080") };

    public static TheoryData<string, ProbeConfigDto> Refused =>
        new()
        {
            { "Readiness", Times },
            { "Readiness", Http with { Tcp = new TcpProbeDto("8080") } },
            { "Readiness", Http with { Command = ["true"] } },
            { "Readiness.Http.Path", Http with { Http = new HttpProbeDto("ready", "8080") } },
            { "Readiness.Http.Path", Http with { Http = new HttpProbeDto(null!, "8080") } },
            { "Readiness.Http.Port", Http with { Http = new HttpProbeDto("/", "http") } },
            { "Readiness.Tcp.Port", Times with { Tcp = new TcpProbeDto("65536") } },
            { "Readiness.Tcp.Port", Times with { Tcp = new TcpProbeDto(null!) } },
            { "Readiness.Command", Times with { Command = [] } },
            { "Readiness.Command", Times with { Command = ["", "--ready"] } },
            { "Readiness.Command", Times with { Command = ["check", null!] } },
            { "Readiness.Command", Times with { Command = ["check", "a\0b"] } },
            { "Readiness.Command", Times with { Command = ["check", new string('a', 1025)] } },
            { "Readiness.Command", Times with { Command = [.. Enumerable.Repeat("a", 65)] } },
            { "Readiness.PeriodSeconds", Http with { PeriodSeconds = 0 } },
        };

    public static TheoryData<ProbeSpecDto> Accepted =>
    [
        new ProbeSpecDto(),
        new ProbeSpecDto(Startup: Http),
        new ProbeSpecDto(Liveness: Times with { Tcp = new TcpProbeDto("1883") }),
        new ProbeSpecDto(Readiness: Times with { Command = ["sh", "-c", "", "two words"], SuccessThreshold = 10 }),
    ];

    [Theory]
    [MemberData(nameof(Refused))]
    public void Wrong_probe_is_refused_with_the_name_of_its_field(string field, ProbeConfigDto probe)
    {
        var probes = new ProbeSpecDto(Readiness: probe);

        Assert.Equal("Probes." + field, Assert.Single(Validate(probes)));
        Assert.Equal(
            "spec.probes." + string.Join('.', field.Split('.').Select(JsonNamingPolicy.CamelCase.ConvertName)),
            Assert.Throws<DeclarationSchemaException>(() => Declare(probes)).Field);
    }

    [Theory]
    [MemberData(nameof(Accepted))]
    public void Probes_are_optional_and_keep_their_values(ProbeSpecDto probes)
    {
        Assert.Empty(Validate(probes));
        Assert.Equal(
            JsonSerializer.Serialize(probes),
            JsonSerializer.Serialize(DeclarationJson.Read<WebServiceDeclaration>(Declare(probes)).Probes));
        Assert.Equal(JsonSerializer.Serialize(probes), JsonSerializer.Serialize(probes.ToDomain().ToDto()));
    }

    /// <summary>Kubernetes refuses another value for these two.</summary>
    [Fact]
    public void Startup_and_liveness_succeed_after_one_answer()
    {
        var twice = Http with { SuccessThreshold = 2 };

        Assert.Equal(["Probes.Startup.SuccessThreshold"], Validate(new ProbeSpecDto(Startup: twice)));
        Assert.Equal(["Probes.Liveness.SuccessThreshold"], Validate(new ProbeSpecDto(Liveness: twice)));
        Assert.Empty(Validate(new ProbeSpecDto(Readiness: twice)));
    }

    [Theory]
    [InlineData("Private", true)]
    [InlineData("Public", false)]
    public void Only_a_private_service_can_have_no_ports(string exposure, bool accepted)
    {
        var spec = WebServiceTestData.CommandSpec();
        var command = new CreateWebService(
            WebServiceTestData.TenantId,
            "worker",
            "group",
            WebServiceCreationMode.Image,
            spec with { Config = spec.Config with { PortMappings = [] } },
            [],
            Enum.Parse<WebServiceExposureMode>(exposure),
            Replicas: 1);

        Assert.Equal(accepted, new CreateWebServiceValidator().Validate(command).IsValid);
        if (accepted)
            Assert.Empty(DeclarationJson.Read<WebServiceDeclaration>(Declare(new ProbeSpecDto(), exposure)).Ports);
        else
            Assert.Equal(
                "spec.ports",
                Assert.Throws<DeclarationSchemaException>(() => Declare(new ProbeSpecDto(), exposure)).Field);
    }

    /// <summary>A list in a record is equal only to itself, so an unchanged command would start a release.</summary>
    [Fact]
    public void Same_command_is_the_same_configuration()
    {
        var probes = new ProbeSpecDto(Readiness: Times with { Command = ["cat", "/tmp/ready"] });
        var spec = WebServiceTestData.CreateSpec() with { Probes = probes.ToDomain() };

        Assert.True(spec.HasSameConfiguration(spec with { Probes = probes.ToDomain() }));
        Assert.Equal(
            new ProcessArguments(["cat", "/tmp/ready"]).GetHashCode(),
            new ProcessArguments(["cat", "/tmp/ready"]).GetHashCode());
    }

    private static IEnumerable<string> Validate(ProbeSpecDto probes) => new WebServiceCommandSpecValidator()
        .Validate(WebServiceTestData.CommandSpec() with { Probes = probes })
        .Errors
        .Select(error => error.PropertyName);

    private static JsonElement Declare(ProbeSpecDto probes, string exposure = "Private") =>
        WebServiceDeclarations.NormalizeAndValidate(
            DeclarationJson.Write(
                new WebServiceDeclaration
                {
                    ResourceGroup = "group",
                    Image = new DeclaredContainerImage("docker.io", "example/worker", "1.0"),
                    Placement = new WebServiceDeclarationPlacement("small"),
                    Ports = ImmutableList<PortMappingDto>.Empty,
                    Probes = probes,
                    Exposure = exposure,
                }));
}
