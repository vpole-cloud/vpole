// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Primitives;
using Pole.Features.Telemetry.Application.Auditing;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Application.Endpoints;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application;

public static class TelemetryFeature
{
    /// <summary>The feature's permissions and how the Mediator finds the group of a targeted destination.</summary>
    public static IServiceCollection AddTelemetryAuthorization(this IServiceCollection services) => services
        .AddTenantPermissions(TelemetryPermissions.Set)
        .AddResourceGroupLocator<TelemetryDestination, TelemetryDestinationGroupLocator>(
            TelemetryDestinationGroupLocator.NotFound,
            TelemetryDestinationGroupLocator.Named);

    public static IServiceCollection AddTelemetryFeature(this IServiceCollection services)
    {
        services.AddTelemetryAuthorization();
        services.AddSingleton(provider => provider.GetRequiredService<IMongoDatabase>()
            .GetCollection<TelemetryDestination>(TelemetryCollections.Destinations));
        services.AddSingleton(TelemetryAudit.DestinationActions);
        services.AddSingleton(
            new SecretDeclarationConsumer(
                TelemetryDeclarationKinds.Destination,
                TelemetryResourceTypes.Destination,
                SecretBindingUsage.TelemetryExport,
                SecretConsumerProjectionPolicy.ControlPlaneOnly,
                SecretConsumerPlacementRequirement.AllowBeforePlacement,
                SecretConsumerValueAccess.GrantedKeys));
        services.AddScoped<IIsolationScopeReferenceGuard, TelemetryDestinationScopeGuard>();
        services.AddScoped<TelemetryDestinationSecretAccess>();
        services.AddScoped<TelemetryDestinationWrites>();
        services.AddScoped<TelemetryDestinationReads>();
        return services;
    }

    public static IEndpointRouteBuilder MapTelemetryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/telemetry");
        group.MapCreateTelemetryDestination();
        group.MapGetTelemetryDestination();
        group.MapListTelemetryDestinations();
        group.MapUpdateTelemetryDestination();
        group.MapDeleteTelemetryDestination();
        return endpoints;
    }
}
