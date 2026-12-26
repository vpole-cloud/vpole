// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Endpoints;
using Xunit;

namespace Pole.Features.ResourceConnections.Tests;

public sealed class ResourceConnectionProblemTests
{
    [Fact]
    public void A_connection_missing_in_the_handler_answers_the_pipeline_not_found_problem()
    {
        var problem = ResourceConnectionHttpProblemMappings.MapNotFound(new ResourceConnectionNotFound("connection-1"));

        Assert.Equal(404, problem.StatusCode);
        Assert.Equal(ResourceConnectionGroupLocator.NotFound.Code, problem.Code);
        Assert.Equal(ResourceConnectionGroupLocator.NotFound.Title, problem.Title);
        Assert.Equal(
            new Dictionary<string, object>
                { [ResourceConnectionGroupLocator.NotFound.ResourceIdName] = "connection-1" },
            problem.Extensions);
    }
}
