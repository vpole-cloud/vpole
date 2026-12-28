// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.Telemetry.Runtime;

public static class TelemetryRuntime
{
    public static IServiceCollection AddTelemetryRuntime(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<TelemetryExporterOptions>()
            .Bind(configuration.GetSection(TelemetryExporterOptions.Section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<TelemetryExporterReconciler>();
        services.AddScoped<TelemetryCollectorInspection>();
        services.AddScoped<InspectTelemetryCollector>(provider =>
            provider.GetRequiredService<TelemetryCollectorInspection>().InspectAsync);
        services.AddHostedService<TelemetryExporterReconciliationService>();
        services.TryAddSingleton<ResolveTelemetryHost>(_ => Dns.GetHostAddressesAsync);
        services.AddScoped<TelemetryDeliveryReader>();
        services.AddHostedService<TelemetryDeliveryCheckService>();
        return services;
    }
}
