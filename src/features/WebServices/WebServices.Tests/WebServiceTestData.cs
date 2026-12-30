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

    internal static WebServiceSpec CreateSpec()
    {
        var probe = new ProbeConfig("/health", "8080", 5, 10, 5, 3, 1);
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
            Metrics: null);
    }

    /// <summary>The same specification as a command takes it.</summary>
    internal static WebServiceCommandSpec CommandSpec()
    {
        var probe = new ProbeConfigDto("/health", "8080", 5, 10, 5, 3, 1);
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
            Metrics: null);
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
