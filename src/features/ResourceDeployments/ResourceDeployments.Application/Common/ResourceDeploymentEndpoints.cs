// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Pole.Features.ResourceDeployments.Application.Endpoints;

namespace Pole.Features.ResourceDeployments.Application.Common;

public static class ResourceDeploymentEndpoints
{
    public const string Route = "/resource-deployments";

    public static IEndpointRouteBuilder MapResourceDeploymentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGroup(Route)
            .WithTags("ResourceDeployments")
            .MapGetResourceDeploymentSetEndpoint()
            .MapGetResourceDeploymentOperationsEndpoint()
            .MapGetResourceDeploymentObservationEndpoint()
            .MapGetResourceDeploymentObservationsEndpoint()
            .MapGetResourceDeploymentDiagnosticsEndpoint()
            .MapGetResourceDeploymentRuntimeLogsEndpoint()
            .MapRetryResourceDeploymentEndpoint();

        return app;
    }
}
