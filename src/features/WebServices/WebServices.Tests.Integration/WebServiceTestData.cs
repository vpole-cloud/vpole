// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Features.Shared.Models;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Domain;
using Pole.Testing;

namespace Pole.Features.WebServices.Tests.Integration;

internal static class WebServiceTestData
{
    internal static WebServiceSpecDto Spec()
    {
        var probe = new ProbeConfigDto("/health", "8080", 5, 10, 5, 3, 1);
        return new WebServiceSpecDto(
            new ImageInfoDto("docker.io", "nginx", "1.27"),
            new WebServiceConfigDto
            {
                EnvironmentVariables = ImmutableDictionary<string, string>.Empty.Add(
                    "ASPNETCORE_ENVIRONMENT",
                    "Development"),
                PortMappings = [new PortMappingDto(80, "8080", "TCP", "http")],
            },
            null,
            new ProbeSpecDto(probe, probe, probe));
    }

    internal static CreateWebServiceRequest Create(string groupId, string name = "web-api") => new(
        new CreateWebServiceRequestBody(
            name,
            groupId,
            Spec(),
            new WebServicePlacementRequest(DeploymentTargetId: TestPlatformDefaults.DeploymentTargetId),
            [],
            Replicas: 2),
        TestPlatformDefaults.TenantId,
        User);

    internal static CurrentUser User { get; } = new(TestPlatformDefaults.UserId, TestPlatformDefaults.UserEmail);

    internal static WebServiceRelease PendingRelease()
    {
        var probe = new ProbeConfig("/health", "8080", InitialDelaySeconds: 5);
        var spec = new WebServiceSpec(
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
        return WebServiceReleaseFactory.CreatePending(
            "507f1f77bcf86cd799439011",
            "507f1f77bcf86cd799439041",
            2,
            WebServiceReleaseAction.Redeploy,
            "test-user",
            "test-user@example.test",
            spec,
            new WebServiceReleaseDeployment(
                "507f1f77bcf86cd799439051",
                "507f1f77bcf86cd799439052",
                ResourceRevision: 2,
                DeploymentGeneration: 3,
                WebServiceReleaseDeploymentOutcome.Pending,
                CompletedAtUtc: null,
                FailureCode: null,
                FailureMessage: null),
            "trace-1",
            "correlation-1",
            new WebServiceReleaseFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow),
            WebServiceExposure.Create(WebServiceExposureMode.Public));
    }
}
