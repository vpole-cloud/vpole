// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Hangfire;
using Microsoft.Extensions.Configuration;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.SeaweedFS.Application.Declarations;
using Pole.Features.SeaweedFS.Application.Lifecycle;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Realtime.Contracts;
using Pole.Features.SeaweedFS.Application.Realtime;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Application.Kubernetes;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.SeaweedFS.Application;

public static class SeaweedFSFeatureRegistration
{
    /// <summary>
    ///     The feature's permissions and how the Mediator finds the group of a targeted SeaweedFS instance, also by its
    ///     resource type, so a Secret binding can target the instance as its consumer.
    /// </summary>
    public static IServiceCollection AddSeaweedFSAuthorization(this IServiceCollection services) => services
        .AddTenantPermissions(SeaweedFSPermissions.Set)
        .AddResourceGroupLocator<SeaweedFSService, SeaweedFSGroupLocator>(
            SeaweedFSGroupLocator.NotFound,
            new NamedResourceType(
                SeaweedFSResourceDeployment.ResourceType.Value,
                SeaweedFSPermissions.Read,
                SeaweedFSPermissions.Write));

    public static IServiceCollection AddSeaweedFSFeature(this IServiceCollection services)
    {
        services.AddSeaweedFSAuthorization();
        services.AddSingleton(
            new BindableTelemetryResource(
                SeaweedFSResourceDeployment.ResourceType,
                SeaweedFSResourceDeployment.GitOpsKind));
        services.TryAddSingleton(sp =>
            sp.GetRequiredService<IMongoDatabase>().GetCollection<SeaweedFSService>("SeaweedFS"));
        services.TryAddSingleton(sp =>
            sp.GetRequiredService<IMongoDatabase>().GetCollection<SeaweedFSBucket>("SeaweedFSBuckets"));
        services.AddScoped<MongoSeaweedFSReads>();
        services.AddScoped<LoadSeaweedFSById>(sp => sp.GetRequiredService<MongoSeaweedFSReads>().LoadAsync);
        services.AddScoped<LoadSeaweedFSBuckets>(sp => sp.GetRequiredService<MongoSeaweedFSReads>().BucketsAsync);
        services.AddScoped<LoadSeaweedFSBucket>(sp => sp.GetRequiredService<MongoSeaweedFSReads>().BucketAsync);
        services.AddScoped<MongoPersistCreatedSeaweedFS>();
        services.AddScoped<PersistCreatedSeaweedFS>(sp =>
            sp.GetRequiredService<MongoPersistCreatedSeaweedFS>().InvokeAsync);
        services.AddSeaweedFSCommands();
        services.TryAddSingleton<SeaweedFSServiceCountQuota>();
        services.TryAddSingleton<SeaweedFSStorageGbQuota>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Quota, SeaweedFSServiceCountQuota>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Quota, SeaweedFSStorageGbQuota>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IQuotaProfile, SeaweedFSQuotaProfile>());
        services.AddScoped<SeaweedFSInstanceChanges>();
        services.AddScoped<SeaweedFSBucketMutations>();
        services.AddScoped<SeaweedFSQueries>();
        services.AddScoped<SeaweedFSCredentialReveal>();
        services.AddScoped<SeaweedFSRetentionJob>();
        services.AddOptions<SeaweedFSSettings>()
            .Configure<IConfiguration>((options, configuration) => configuration.GetSection("SeaweedFS").Bind(options))
            .Validate(
                options => options.DeletionRetention > TimeSpan.Zero,
                "SeaweedFS deletion retention must be positive.")
            .Validate(
                options => options.NativeCleanupTimeout > TimeSpan.Zero,
                "SeaweedFS native cleanup timeout must be positive.")
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(RealtimeTopic.GroupScoped<SeaweedFSService>(SeaweedFSRealtime.Topic, SeaweedFSPermissions.Read));
        services.AddSingleton(SeaweedFSAudit.Actions);
        services.AddSingleton(SeaweedFSAudit.BucketActions);
        services.AddSeaweedFSDeclarations();
        services.AddSeaweedFSRuntime();
        services.AddSeaweedFSConnections();
        return services;
    }

    private static IServiceCollection AddSeaweedFSCommands(this IServiceCollection services)
    {
        services.AddScoped<MongoLoadSeaweedFSByName>();
        services.AddScoped<LoadSeaweedFSByName>(sp => sp.GetRequiredService<MongoLoadSeaweedFSByName>().InvokeAsync);
        services.AddScoped<ReloadSeaweedFS>(sp => sp.GetRequiredService<MongoLoadSeaweedFSByName>().ReloadAsync);
        services.AddScoped<MongoPersistConfiguredSeaweedFS>();
        services.AddScoped<PersistConfiguredSeaweedFS>(sp =>
            sp.GetRequiredService<MongoPersistConfiguredSeaweedFS>().InvokeAsync);
        services.AddScoped<MongoBeginSeaweedFSDeletion>();
        services.AddScoped<BeginSeaweedFSDeletion>(sp =>
            sp.GetRequiredService<MongoBeginSeaweedFSDeletion>().InvokeAsync);
        services.AddScoped<SeaweedFSReferenceResolver>();
        services.AddScoped<SeaweedFSProvisioning>();
        services.AddScoped<SeaweedFSCommandTransaction>();
        return services;
    }

    private static IServiceCollection AddSeaweedFSDeclarations(this IServiceCollection services)
    {
        services.AddScoped<SeaweedFSDeclarationPlanner>();
        services.AddScoped<SeaweedFSDeclarationReferences>();
        services.AddScoped<SeaweedFSDeclarationExecution>();
        services.AddScoped<SeaweedFSDeclarationAdoption>();
        services.AddScoped<SeaweedFSDeclarationLifecycle>();
        services.AddScoped<DeclarativeSeaweedFSProvider>();
        services.AddScoped<IDeclarativeResourceProvider>(sp => sp.GetRequiredService<DeclarativeSeaweedFSProvider>());
        services.AddScoped<IDeclarativeResourceLifecycleProvider>(sp =>
            sp.GetRequiredService<DeclarativeSeaweedFSProvider>());
        services.AddScoped<IDeclarativeLifecycleDependencyProvider>(sp =>
            sp.GetRequiredService<DeclarativeSeaweedFSProvider>());
        services.AddSingleton(
            new ResourceConnectionDeclarationKind(
                SeaweedFSResourceDeployment.GitOpsKind,
                SeaweedFSResourceDeployment.ResourceType));
        return services;
    }

    public static IServiceProvider ScheduleSeaweedFSRecurringJobs(this IServiceProvider services)
    {
        RecurringJob.AddOrUpdate<SeaweedFSRetentionJob>(
            "seaweedfs-retention",
            job => job.ProcessAsync(CancellationToken.None),
            Cron.Minutely());
        return services;
    }
}
