// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Auditing;
using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Application.Declarations;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Application.Endpoints;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Application.Sources;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application;

public static class TelemetryFeature
{
    /// <summary>The feature's permissions and how the Mediator finds the group of a targeted destination.</summary>
    public static IServiceCollection AddTelemetryAuthorization(this IServiceCollection services) => services
        .AddTenantPermissions(TelemetryPermissions.Set)
        .AddResourceGroupLocator<TelemetryDestination, TelemetryDestinationGroupLocator>(
            TelemetryDestinationGroupLocator.NotFound,
            TelemetryDestinationGroupLocator.Named)
        .AddResourceGroupLocator<TelemetryGroupDefault, TelemetryGroupDefaultLocator>(
            TelemetryGroupDefaultLocator.GroupNotFound);

    public static IServiceCollection AddTelemetryFeature(this IServiceCollection services)
    {
        services.AddTelemetryAuthorization();
        services.AddSingleton(provider => provider.GetRequiredService<IMongoDatabase>()
            .GetCollection<TelemetryDestination>(TelemetryCollections.Destinations));
        services.AddSingleton(provider => provider.GetRequiredService<IMongoDatabase>()
            .GetCollection<TelemetryBinding>(TelemetryCollections.Bindings));
        services.AddSingleton(provider => provider.GetRequiredService<IMongoDatabase>()
            .GetCollection<TelemetryGroupDefault>(TelemetryCollections.GroupDefaults));
        services.AddSingleton(TelemetryAudit.DestinationActions);
        services.AddSingleton(TelemetryBindingAudit.BindingActions);
        services.AddSingleton(TelemetryBindingAudit.DefaultActions);
        services.AddTelemetryDeclarations();
        services.AddScoped<IIsolationScopeReferenceGuard, TelemetryDestinationScopeGuard>();
        services.AddScoped<TelemetryDestinationSecretAccess>();
        services.AddScoped<TelemetryDestinationWrites>();
        services.AddScoped<TelemetryDestinationReads>();
        services.AddScoped<TelemetryDestinationReferences>();
        services.AddScoped<TelemetryDestinationConnections>();
        services.AddScoped<TelemetryCredentialChanges>();
        services.AddSingleton<BindableTelemetryResources>();
        services.AddScoped<TelemetryBindingWrites>();
        services.AddScoped<TelemetryGroupDefaultWrites>();
        services.AddScoped<TelemetryBindingCleanup>();
        services.AddScoped<EffectiveTelemetryReads>();
        services.AddScoped<TelemetryBindingViews>();
        services.AddScoped<LoadEffectiveTelemetryDestinations>(provider =>
            provider.GetRequiredService<EffectiveTelemetryReads>().LoadEffectiveAsync);
        services.AddScoped<TelemetryMetricsEndpointReads>();
        services.AddScoped<LoadTelemetryMetricsEndpoints>(provider =>
            provider.GetRequiredService<TelemetryMetricsEndpointReads>().LoadAsync);
        services.AddScoped<LoadTelemetryDestination>(provider =>
            provider.GetRequiredService<TelemetryDestinationConnections>().DescribeAsync);
        services.AddScoped<ReadTelemetryDestinationCredentials>(provider =>
            provider.GetRequiredService<TelemetryDestinationConnections>().ReadCredentialsAsync);
        return services;
    }

    /// <summary>Stops the start of a server with repeated or incomplete telemetry registrations.</summary>
    public static void ValidateTelemetrySources(this IServiceProvider services) =>
        _ = services.GetRequiredService<BindableTelemetryResources>();

    public static IEndpointRouteBuilder MapTelemetryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/telemetry");
        group.MapCreateTelemetryDestination();
        group.MapGetTelemetryDestination();
        group.MapListTelemetryDestinations();
        group.MapUpdateTelemetryDestination();
        group.MapDeleteTelemetryDestination();
        group.MapGetTelemetryBinding();
        group.MapSetTelemetryBinding();
        group.MapRemoveTelemetryBinding();
        group.MapGetTelemetryGroupDefault();
        group.MapSetTelemetryGroupDefault();
        group.MapRemoveTelemetryGroupDefault();
        return endpoints;
    }
}
