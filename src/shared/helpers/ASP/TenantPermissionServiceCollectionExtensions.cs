// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Pole.Features.Core.Multitenancy;

namespace Pole.ASP.Helpers;

public static class TenantPermissionServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Declares a feature's permissions. The catalog validates every set when the host starts.</summary>
        public IServiceCollection AddTenantPermissions(TenantPermissionSet permissions)
        {
            // Registering the same feature twice is harmless; two different sets in one namespace are not.
            if (!services.Any(descriptor => descriptor.ServiceType == typeof(TenantPermissionSet) &&
                    ReferenceEquals(descriptor.ImplementationInstance, permissions)))
                services.AddSingleton(permissions);
            return services.AddTenantPermissionCatalog();
        }

        public IServiceCollection AddTenantPermissionCatalog()
        {
            services.TryAddSingleton(provider =>
                new TenantPermissionCatalog(provider.GetServices<TenantPermissionSet>()));
            services.TryAddSingleton<IResourceGroupAccessResolver, TenantWideResourceGroupAccessResolver>();
            services.TryAddScoped<ITenantPermissionEvaluator, TenantPermissionEvaluator>();
            if (services.All(descriptor => descriptor.ImplementationType != typeof(TenantPermissionStartupValidation)))
                services.AddHostedService<TenantPermissionStartupValidation>();
            return services;
        }
    }
}

/// <summary>
///     Prevents startup with an invalid catalog, or with an endpoint whose operation is unclassified or
///     requires an undeclared permission. Building the endpoints runs their declaration conventions.
/// </summary>
public sealed class TenantPermissionStartupValidation(
    IServiceProvider services
) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = services.GetRequiredService<TenantPermissionCatalog>();
        _ = services.GetService<EndpointDataSource>()?.Endpoints;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
