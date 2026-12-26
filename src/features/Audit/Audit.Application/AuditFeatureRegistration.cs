// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Application.Endpoints;
using Pole.Features.Audit.Application.Mongo;
using Pole.Features.Audit.Application.Network;
using Pole.Features.Audit.Application.Reads;
using Pole.Features.Audit.Application.Records;
using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Application;

public static class AuditFeatureRegistration
{
    /// <summary>
    ///     Registers the tenant and platform audit stores. Features contribute actions by registering
    ///     <see cref="TenantAuditActions" /> and <see cref="PlatformAuditActions" /> singletons; resolve
    ///     <see cref="TenantAuditActionCatalog" /> and <see cref="PlatformAuditActionCatalog" /> during startup
    ///     to reject invalid registrations.
    /// </summary>
    public static IServiceCollection AddAuditFeature(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddTenantPermissions(AuditPermissions.Set);
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<AuditSettings>, AuditSettingsValidator>());
        services.AddOptions<AuditSettings>()
            .Bind(configuration.GetSection(AuditSettings.SectionName))
            .ValidateOnStart();
        services.TryAddSingleton(serviceProvider => serviceProvider
            .GetRequiredService<IOptions<AuditSettings>>()
            .Value);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<AuditRecordExpiry>(serviceProvider =>
        {
            var retentionDays = serviceProvider.GetRequiredService<AuditSettings>().RetentionDays;
            return occurredAtUtc => occurredAtUtc.AddDays(retentionDays);
        });
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.TryAddSingleton<AuditNetworkLookup>();
        services.TryAddSingleton<AuditRequestContextReader>();
        services.TryAddSingleton<TenantAuditActionCatalog>();
        services.TryAddSingleton(serviceProvider => serviceProvider.GetRequiredService<IMongoDatabase>()
            .GetCollection<TenantAuditRecord>(AuditCollections.TenantAuditRecords));
        services.TryAddSingleton<MongoAppendTenantAuditRecord>();
        services.TryAddSingleton<AppendTenantAuditRecord>(serviceProvider => serviceProvider
            .GetRequiredService<MongoAppendTenantAuditRecord>()
            .InvokeAsync);
        services.TryAddSingleton<AppendTenantAuditRecords>(serviceProvider => serviceProvider
            .GetRequiredService<MongoAppendTenantAuditRecord>()
            .InvokeManyAsync);
        services.AddActorContext();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IActorTransactionFactory, UserActorTransactions>());
        services.TryAddScoped<IActorTransaction, ScopeActorTransaction>();
        services.TryAddScoped<IActorCommandTransaction, ActorCommandTransaction>();
        services.TryAddSingleton<LoadAuditRecordPage>();
        services.TryAddSingleton<PlatformAuditActionCatalog>();
        services.TryAddSingleton(serviceProvider => serviceProvider.GetRequiredService<IMongoDatabase>()
            .GetCollection<PlatformAuditRecord>(AuditCollections.PlatformAuditRecords));
        services.TryAddSingleton<MongoAppendPlatformAuditRecord>();
        services.TryAddSingleton<AppendPlatformAuditRecord>(serviceProvider => serviceProvider
            .GetRequiredService<MongoAppendPlatformAuditRecord>()
            .InvokeAsync);
        services.TryAddSingleton<LoadPlatformAuditRecordPage>();
        services.TryAddSingleton<LoadPlatformAuditPeople>();
        return services;
    }

    /// <summary>Maps the audit reads under a tenant-scoped, authenticated group.</summary>
    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/audit-records").WithTags("Audit");
        group.MapListTenantAuditRecords();
        group.MapListResourceAuditRecords();
        return endpoints;
    }

    /// <summary>
    ///     Maps the platform audit reads. The caller supplies a group without tenant context that requires a
    ///     platform administrator.
    /// </summary>
    public static IEndpointRouteBuilder MapPlatformAuditEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapListPlatformAuditRecords();
        endpoints.MapListPlatformAuditPeople();
        return endpoints;
    }
}
