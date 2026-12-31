// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Shared.Models;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;
using Pole.Workloads;

namespace Pole.Features.WebServices.Tests;

internal static class WebServiceTestData
{
    internal const string TenantId = "507f1f77bcf86cd799439011";

    internal static ProbeConfig HttpCheck(string path, string port) => new(new HttpProbe(path, port), 10, 10, 5, 3, 1);

    internal static WebServiceSpec CreateSpec()
    {
        var probe = new ProbeConfig(new HttpProbe("/health", "8080"), 5, 10, 5, 3, 1);
        return new WebServiceSpec(
            new ImageInfo("docker.io", "nginx", "1.27", SecretName: null),
            new WebServiceConfig
            {
                EnvironmentVariables = ImmutableDictionary<string, string>.Empty.Add(
                    "ASPNETCORE_ENVIRONMENT",
                    "Development"),
                PortMappings = [new PortMapping(80, "8080", "TCP", "http")],
            },
            Autoscaling: null,
            new ProbeSpec(probe, probe, probe),
            InternetAccess: false,
            Metrics: null,
            Command: null,
            Args: null,
            UserId: null);
    }

    /// <summary>A specification with a value for every setting, so that a test can change each of them.</summary>
    internal static WebServiceSpec CompleteSpec() => new(
        new ImageInfo("docker.io", "nginx", "1.27", "registry-credential"),
        new WebServiceConfig
        {
            EnvironmentVariables = ImmutableDictionary<string, string>.Empty.Add("MODE", "production"),
            PortMappings = [new PortMapping(80, "8080", "TCP", "http")],
            ConnectionEnvironmentReferences = ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty.Add(
                "DB_NAME",
                new ConnectionEnvironmentReference("507f1f77bcf86cd799439001", "Configuration", "database")),
            SecretEnvironmentReferences = ImmutableDictionary<string, SecretEnvironmentReference>.Empty.Add(
                "DB_PASSWORD",
                new SecretEnvironmentReference("507f1f77bcf86cd799439002", "password")),
        },
        new AutoscalingSpec(1, 3, new AutoscalingMetric("cpu", 70)),
        new ProbeSpec(
            new ProbeConfig(new HttpProbe("/startup", "8080"), 1, 2, 3, 4, 1),
            new ProbeConfig(new TcpProbe("8081"), 5, 6, 7, 8, 1),
            new ProbeConfig(new CommandProbe(new ProcessArguments(["cat", "/tmp/ready"])), 9, 10, 11, 12, 2)),
        InternetAccess: true,
        new WebServiceMetrics(9090, "/stats"),
        new ProcessArguments(["node", "--enable-source-maps"]),
        new ProcessArguments(["worker.js", "--queue=mail"]),
        UserId: 1000);

    /// <summary>The same specification as a command takes it.</summary>
    internal static WebServiceCommandSpec CommandSpec()
    {
        var probe = new ProbeConfigDto(5, 10, 5, 3, 1, new HttpProbeDto("/health", "8080"));
        return new WebServiceCommandSpec(
            new WebServiceImageReference("docker.io", "nginx", "1.27"),
            new WebServiceConfiguration(
                ImmutableDictionary<string, string>.Empty.Add("ASPNETCORE_ENVIRONMENT", "Development"),
                [new PortMappingDto(80, "8080", "TCP", "http")],
                ImmutableDictionary<string, WebServiceSecretKey>.Empty,
                ConnectionEnvironmentReferences: null),
            Autoscaling: null,
            new ProbeSpecDto(probe, probe, probe),
            InternetAccess: false,
            Metrics: null,
            Command: null,
            Args: null,
            UserId: null);
    }

    internal static ResourceDeploymentComputeConfiguration ComputeForTarget(string targetId) => new(
        "507f1f77bcf86cd799439019",
        targetId,
        "General purpose",
        new ResourceDeploymentComputeResourceValues(250, 256),
        new ResourceDeploymentComputeResourceValues(1000, 1024),
        ComputeArchitecture.Any,
        [],
        [],
        [],
        [],
        [],
        RuntimeClassName: null);
}
