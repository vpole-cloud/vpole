// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pole.ASP.Helpers;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Realtime.Contracts;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Kubernetes;
using Pole.Features.RedisServices.Application.Lifecycle;
using Pole.Features.RedisServices.Application.Search;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Search.Contracts;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.RedisServices.Application;

public static class RedisServicesFeatureRegistration
{
    /// <summary>
    ///     The feature's permissions and how the Mediator finds the group of a targeted Redis service, also by its
    ///     resource type, so a Secret binding can target the service as its consumer.
    /// </summary>
    public static IServiceCollection AddRedisServicesAuthorization(this IServiceCollection services) => services
        .AddTenantPermissions(RedisServicesPermissions.Set)
        .AddResourceGroupLocator<Redis, RedisGroupLocator>(
            RedisGroupLocator.NotFound,
            new NamedResourceType(
                RedisResourceDeployment.ResourceType.Value,
                RedisServicesPermissions.Read,
                RedisServicesPermissions.Write));

    public static IServiceCollection AddRedisServicesFeature(this IServiceCollection services)
    {
        services.AddRedisServicesAuthorization();
        services.AddSingleton(RedisAudit.Actions);
        services.AddSingleton(RealtimeTopic.GroupScoped<Redis>("redis", RedisServicesPermissions.Read));
        services.AddSingleton<SearchSourceType>(RedisServiceSearchProjection.SourceType);
        services.AddRedisPersistence();
        services.AddScoped<RedisReferenceResolver>();
        services.AddScoped<RedisProvisioning>();
        services.AddScoped<RedisCommandTransaction>();
        services.AddScoped<RedisPlacements>();
        services.AddSingleton(
            new ResourceConnectionDeclarationKind("RedisService", RedisResourceDeployment.ResourceType));
        services.AddSingleton(new ResourceConnectionSourceCapability(RedisResourceDeployment.ResourceType));
        services.AddSingleton(new BindableTelemetryResource(RedisResourceDeployment.ResourceType, "RedisService"));
        services.TryAddSingleton<RedisServiceCountQuota>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Quota, RedisServiceCountQuota>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IQuotaProfile, RedisQuotaProfile>());
        services.TryAddScoped<RunMongoOutcomeTransaction<FinalizeRedisDeletionOutcome>>(serviceProvider =>
            serviceProvider.GetRequiredService<MongoRunTransaction>().InvokeOutcomeAsync);
        services.TryAddScoped<RedisResourceDeploymentAdapter>();
        services.TryAddScoped<RedisResourceDeploymentObserver>();
        services.TryAddScoped<RedisResourceDeploymentChangeSource>();
        services.AddSingleton(
            ResourceDeploymentObserverDescriptor
                .Create<RedisResourceDeploymentObserver, RedisResourceDeploymentChangeSource>(
                    RedisResourceDeployment.ResourceType));
        services.AddSingleton(RedisResourceDeploymentAdapterRegistration.Descriptor);
        return services;
    }
}
