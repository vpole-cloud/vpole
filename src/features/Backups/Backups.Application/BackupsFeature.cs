// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Hangfire;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Backups.Application.Archives;
using Pole.Features.Backups.Application.Commands;
using Pole.Features.Backups.Application.Declarations;
using Pole.Features.Backups.Application.Destinations;
using Pole.Features.Backups.Application.Endpoints;
using Pole.Features.Backups.Application.Jobs;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Application.Operations;
using Pole.Features.Backups.Application.Policies;
using Pole.Features.Backups.Application.Providers;
using Pole.Features.Backups.Application.Reconciliation;
using Pole.Features.Backups.Contracts;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Workloads;

namespace Pole.Features.Backups.Application;

public static class BackupsFeature
{
    /// <summary>
    ///     The feature's permissions and how the Mediator finds the group of a targeted destination, policy, archive or
    ///     operation. A destination or a policy is also found by its name, and a destination by its resource type and kind,
    ///     for a Secret binding that names it as its consumer.
    /// </summary>
    public static IServiceCollection AddBackupsAuthorization(this IServiceCollection services) => services
        .AddTenantPermissions(BackupsPermissions.Set)
        .AddResourceGroupLocator<BackupDestination, BackupDestinationGroupLocator>(
            BackupDestinationGroupLocator.NotFound,
            BackupDestinationGroupLocator.Named)
        .AddResourceGroupLocator<BackupPolicy, BackupPolicyGroupLocator>(BackupPolicyGroupLocator.NotFound)
        .AddResourceGroupLocator<BackupArchive, BackupArchiveGroupLocator>(BackupArchiveGroupLocator.NotFound)
        .AddResourceGroupLocator<BackupOperation, BackupOperationGroupLocator>(BackupOperationGroupLocator.NotFound);

    public static IServiceCollection AddBackupsFeature(this IServiceCollection services)
    {
        services.AddBackupsAuthorization();
        services.AddBackupsMongo();
        services.AddBackupDeclarations();
        services.AddScoped<IIsolationScopeReferenceGuard, BackupDestinationScopeGuard>();
        services.AddScoped<BackupProviderCatalog>();
        services.AddScoped<FindBackupSourceKind>();
        services.AddSingleton(BackupAudit.DestinationActions);
        services.AddSingleton(BackupAudit.PolicyActions);
        services.AddScoped<BackupAuditTrail>();
        services.AddScoped<BackupDestinationWrites>();
        services.AddScoped<BeginBackupPolicyDeletion>();
        services.AddScoped<BackupDestinationDeletion>();
        services.AddScoped<BackupCommandTransaction>();
        services.AddScoped<CreateBackupArchive>();
        services.AddScoped<RetireBackupArchive>();
        services.AddScoped<BackupPolicyWrites>();
        services.AddSingleton<BackupCatalogReadLimit>();
        services.AddScoped<BackupArchiveAccess>();
        services.AddScoped<RequestManualBackup>();
        services.AddScoped<RequestBackupRestore>();
        services.AddScoped<CheckBackupRestoreProfiles>();
        services.AddScoped<VerifyBackupRestoreTarget>();
        services.AddScoped<ScheduledBackupHistory>();
        services.AddScoped<LoadArchiveBackupCatalog>();
        services.AddScoped<RestoreTargetCreations>();
        services.AddScoped<RecordRestoreTargetCreation>(sp =>
            sp.GetRequiredService<RestoreTargetCreations>().RecordAsync);
        services.AddScoped<BackupDestinationQueries>();
        services.AddScoped<BackupPolicyQueries>();
        services.AddScoped<BackupArchiveQueries>();
        services.AddScoped<LoadBackupOperationHistory>();
        services.AddScoped<LoadBackupOperation>();
        services.AddScoped<ApplyBackupPolicy>();
        services.AddScoped<ExecuteBackupOperation>();
        services.AddScoped<ExecuteBackupCopy>();
        services.AddScoped<ExecuteBackupRestore>();
        services.AddScoped<BackupRecoveryScanner>();
        services.AddScoped<ObserveBackupArchiveHistory>();
        services.AddScoped<BackupArchiveHistoryJob>();
        services.AddScoped<BackupPolicyJob>();
        services.AddScoped<BackupOperationJob>();
        services.AddScoped<BackupRecoveryJob>();
        services.AddScoped<BackupSourceLifecycle>();
        services.AddScoped<ForgetRetiredArchive>();
        services.AddScoped<BackupDestinationPlacementAdapter>();
        services.AddSingleton(
            ResourceDeploymentAdapterDescriptor.Create<BackupDestinationPlacementAdapter>(
                BackupResourceTypes.Destination,
                ResourcePlacementCapability.MultiTarget));
        return services;
    }

    /// <summary>
    ///     Rejects invalid providers and a provider whose resource type has no named resource-group locator, which
    ///     policy creation needs to authorize the source in its group.
    /// </summary>
    public static void ValidateBackupProviders(this IServiceProvider services)
    {
        using var scope = services.CreateScope();
        _ = scope.ServiceProvider.GetRequiredService<BackupProviderCatalog>();
        var locators = scope.ServiceProvider.GetRequiredService<ResourceGroupLocators>();
        var unlocated = scope.ServiceProvider
            .GetServices<IBackupProvider>()
            .Select(provider => provider.ResourceType)
            .Where(resourceType => locators.FindNamed(resourceType) is null)
            .ToArray();
        if (unlocated.Length > 0)
            throw new InvalidOperationException(
                $"Backup source types without a named resource-group locator: {string.Join(", ", unlocated)}.");
    }

    public static IServiceProvider ScheduleBackupRecurringJobs(this IServiceProvider services)
    {
        RecurringJob.AddOrUpdate<BackupRecoveryJob>(
            "recover-backup-work",
            job => job.RecoverAsync(CancellationToken.None),
            Cron.Minutely);
        return services;
    }

    public static IEndpointRouteBuilder MapBackupsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGroup("/backups").MapBackupRoutes();
        return endpoints;
    }
}
