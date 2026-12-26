// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Pole.Tests.E2E.Infrastructure;
using Projects;
using Xunit;

namespace Pole.Tests.E2E;

public sealed class KeycloakEndpointTests
{
    [Fact]
    public async Task Aspire_holds_the_E2E_port_of_Keycloak_from_the_start()
    {
        await using var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Pole_AppHost>(
            PoleE2EFixture.CreateAppHostArguments(
                "key.pem",
                "envelope.key",
                "client",
                "scratch",
                "pole-test",
                "p",
                "p",
                "p",
                "p",
                "p"));

        var endpoint = Assert.Single(
            appHost.Resources
                .Single(resource => resource.Name == "pole-keycloak")
                .Annotations
                .OfType<EndpointAnnotation>(),
            endpoint => endpoint.Name == "http");

        // A port that is chosen here and bound only by the container can be taken while the images download.
        Assert.Null(endpoint.Port);
        Assert.True(endpoint.IsProxied);
    }
}
