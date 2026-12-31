// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Pole.Features.SeaweedFS.Application.Endpoints.Buckets;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;

namespace Pole.Features.SeaweedFS.Application.Common;

public static class SeaweedFSEndpoints
{
    public static IEndpointRouteBuilder MapSeaweedFSEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/seaweedfs").WithTags("SeaweedFS");
        group.MapSeaweedFSServiceEndpoints();
        group.MapSeaweedFSBucketEndpoints();
        return app;
    }

    private static void MapSeaweedFSServiceEndpoints(this IEndpointRouteBuilder group)
    {
        group.MapListSeaweedFSEndpoint();
        group.MapGetSeaweedFSServiceEndpoint();
        group.MapGetSeaweedFSCapacityEndpoint();
        group.MapCreateSeaweedFSServiceEndpoint();
        group.MapUpdateSeaweedFSServiceEndpoint();
        group.MapGetSeaweedFSServiceDeletionEndpoint();
        group.MapDeleteSeaweedFSServiceEndpoint();
        group.MapRestoreSeaweedFSServiceEndpoint();
        group.MapEraseSeaweedFSServiceEndpoint();
        group.MapGetSeaweedFSCredentialsEndpoint();
    }

    private static void MapSeaweedFSBucketEndpoints(this IEndpointRouteBuilder group)
    {
        group.MapListSeaweedFSBucketsEndpoint();
        group.MapCreateSeaweedFSBucketEndpoint();
        group.MapDeleteSeaweedFSBucketEndpoint();
        group.MapRestoreSeaweedFSBucketEndpoint();
        group.MapEraseSeaweedFSBucketEndpoint();
        group.MapRotateSeaweedFSBucketCredentialsEndpoint();
        group.MapGetSeaweedFSBucketCredentialsEndpoint();
    }
}
