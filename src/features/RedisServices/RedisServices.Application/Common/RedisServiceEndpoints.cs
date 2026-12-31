// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Pole.Features.RedisServices.Application.Endpoints;

namespace Pole.Features.RedisServices.Application.Common;

public static class RedisServiceEndpoints
{
    public const string Route = "/redis-services";

    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapRedisServiceEndpoints()
        {
            app.MapGroup(Route)
                .WithTags("RedisServices")
                .MapCreateRedisServiceEndpoint()
                .MapUpdateRedisServiceEndpoint()
                .MapDeleteRedisServiceEndpoint()
                .MapGetRedisServiceDeletionEndpoint()
                .MapRestoreRedisServiceEndpoint()
                .MapEraseRedisServiceEndpoint()
                .MapGetRedisServiceByIdEndpoint()
                .MapGetRedisServicesEndpoint();

            return app;
        }
    }
}
