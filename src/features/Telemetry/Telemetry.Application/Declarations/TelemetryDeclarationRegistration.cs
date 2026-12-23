// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Primitives;

namespace Pole.Features.Telemetry.Application.Declarations;

internal static class TelemetryDeclarationRegistration
{
    public static IServiceCollection AddTelemetryDeclarations(this IServiceCollection services)
    {
        services.AddSingleton(
            new SecretDeclarationConsumer(
                TelemetryDeclarationKinds.Destination,
                TelemetryResourceTypes.Destination,
                SecretBindingUsage.TelemetryExport,
                SecretConsumerProjectionPolicy.ControlPlaneOnly,
                SecretConsumerPlacementRequirement.AllowBeforePlacement,
                SecretConsumerValueAccess.GrantedKeys));
        services.AddScoped<TelemetryGitOwnership>();
        services.AddScoped<TelemetryDeclarationReferences>();
        services.AddScoped<DeclarativeTelemetryDestinationProvider>();
        services.AddScoped<DeclarativeTelemetryBindingProvider>();
        services.AddScoped<IDeclarativeResourceProvider>(provider =>
            provider.GetRequiredService<DeclarativeTelemetryDestinationProvider>());
        services.AddScoped<IDeclarativeResourceProvider>(provider =>
            provider.GetRequiredService<DeclarativeTelemetryBindingProvider>());
        services.AddScoped<IDeclarativeLifecycleDependencyProvider, TelemetryDeclarationDependencies>();
        return services;
    }
}
