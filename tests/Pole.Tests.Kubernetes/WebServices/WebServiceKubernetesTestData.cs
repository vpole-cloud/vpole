// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Shared.Models;
using Pole.Features.WebServices.Domain;

namespace Pole.Tests.Kubernetes.WebServices;

internal static class WebServiceKubernetesTestData
{
    internal static WebServiceSpec Spec()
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
}
