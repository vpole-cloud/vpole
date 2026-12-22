// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Backups.Application;
using Pole.Features.Telemetry.Application;
using Pole.Features.Functions.Application;
using Pole.Features.Postgres.Application;
using Pole.Features.RedisServices.Application;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.SeaweedFS.Application;
using Pole.Features.WebServices.Application;

namespace Pole.Server.Extensions;

/// <summary>Feature composition for the statically shipped workload and service providers.</summary>
public static class ServiceFeatures
{
    public static IServiceCollection AddServiceFeatures(
        this IServiceCollection services,
        IConfiguration configuration) => services
        .AddFunctionAppsFeature()
        .AddWebServicesFeature()
        .AddBackupsFeature()
        .AddTelemetryFeature()
        .AddRedisServicesFeature()
        .AddSeaweedFSFeature()
        .AddResourceConnectionsFeature()
        .AddPostgresFeature(configuration);
}
