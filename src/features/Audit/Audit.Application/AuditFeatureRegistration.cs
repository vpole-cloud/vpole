// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Pole.Features.Audit.Application.Mongo;
using Pole.Features.Audit.Application.Records;
using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Application;

public static class AuditFeatureRegistration
{
    /// <summary>
    ///     Registers the audit store. Features contribute actions by registering a
    ///     <see cref="TenantAuditActions" /> singleton; resolve <see cref="TenantAuditActionCatalog" />
    ///     during startup to reject invalid registrations.
    /// </summary>
    public static IServiceCollection AddAuditFeature(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<AuditSettings>, AuditSettingsValidator>());
        services.AddOptions<AuditSettings>()
            .Bind(configuration.GetSection(AuditSettings.SectionName))
            .ValidateOnStart();
        services.TryAddSingleton(serviceProvider => serviceProvider
            .GetRequiredService<IOptions<AuditSettings>>()
            .Value);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<TenantAuditActionCatalog>();
        services.TryAddSingleton(serviceProvider => serviceProvider
            .GetRequiredService<IMongoDatabase>()
            .GetCollection<TenantAuditRecord>(AuditCollections.TenantAuditRecords));
        services.TryAddSingleton<MongoAppendTenantAuditRecord>();
        services.TryAddSingleton<AppendTenantAuditRecord>(serviceProvider => serviceProvider
            .GetRequiredService<MongoAppendTenantAuditRecord>()
            .InvokeAsync);
        return services;
    }
}
