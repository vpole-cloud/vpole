// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Hangfire;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Realtime.Contracts;
using Pole.Features.ResourceConnections.Application.Auditing;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Declarations;
using Pole.Features.ResourceConnections.Application.Endpoints;
using Pole.Features.ResourceConnections.Application.Jobs;
using Pole.Features.ResourceConnections.Application.Kubernetes;
using Pole.Features.ResourceConnections.Application.Realtime;
using Pole.Features.ResourceConnections.Application.Reconciliation;
using Pole.Features.ResourceConnections.Application.Recovery;
using Pole.Features.ResourceConnections.Application.References;
using Pole.Features.ResourceConnections.Application.Topology;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;

namespace Pole.Features.ResourceConnections.Application;

public static class ResourceConnectionsFeature
{
    public static IServiceCollection AddResourceConnectionsFeature(this IServiceCollection services)
    {
        services.AddTenantPermissions(ResourceConnectionsPermissions.Set)
            .AddMultiGroupResourceLocator<ResourceConnection, ResourceConnectionGroupLocator>(
                ResourceConnectionGroupLocator.NotFound,
                new NamedResourceType(
                    ResourceConnectionResourceType.Id.Value,
                    ResourceConnectionsPermissions.Read,
                    ResourceConnectionsPermissions.Write,
                    DeclarativeResourceConnectionProvider.ResourceKind));
        // A connection belongs to both its resources' groups: each hint carries both, and reaches only recipients who
        // read both. Resource IDs only filter hints, like the list's source query.
        services.AddSingleton(
            RealtimeTopic.GroupScoped(ResourceConnectionRealtime.Topic, ResourceConnectionsPermissions.Read));
        services.AddSingleton(ResourceConnectionAudit.Actions);
        services.TryAddSingleton(provider => provider
            .GetRequiredService<IMongoDatabase>()
            .GetCollection<ResourceConnection>("ResourceConnections"));
        services.TryAddSingleton(provider => provider
            .GetRequiredService<IMongoDatabase>()
            .GetCollection<ResourceConnectionCleanupTombstone>("ResourceConnectionCleanupTombstones"));
        services.TryAddScoped<ResourceConnectionAuditEntries>();
        services.TryAddScoped<MongoCreateResourceConnection>();
        services.TryAddScoped<ResourceConnectionPlacements>();
        services.TryAddScoped<ResourceConnectionTopologyAdmission>();
        services.AddScoped<DeclarativeResourceConnectionProvider>();
        services.AddScoped<IDeclarativeResourceProvider>(provider =>
            provider.GetRequiredService<DeclarativeResourceConnectionProvider>());
        services.AddScoped<IDeclarativeResourceLifecycleProvider>(provider =>
            provider.GetRequiredService<DeclarativeResourceConnectionProvider>());
        services.AddScoped<IDeclarativeLifecycleDependencyProvider>(provider =>
            provider.GetRequiredService<DeclarativeResourceConnectionProvider>());
        services.AddScoped<IDeclarativeAdoptionPreviewProvider>(provider =>
            provider.GetRequiredService<DeclarativeResourceConnectionProvider>());
        services.TryAddScoped<ResourceConnectionEndpointCatalog>();
        services.AddScoped<ResourceConnectionReferenceProvider>();
        services.AddScoped<ResourceConnectionReferencePlanning>();
        services.AddScoped<LoadResourceConnectionReferencePlanning>(provider =>
            provider.GetRequiredService<ResourceConnectionReferencePlanning>().ReadAsync);
        services.AddScoped<FenceResourceConnectionReferencePlanning>(provider =>
            provider.GetRequiredService<ResourceConnectionReferencePlanning>().FenceAsync);
        services.AddScoped<AdmitResourceConnectionReferences>(provider =>
            provider.GetRequiredService<ResourceConnectionReferenceProvider>().AdmitAsync);
        services.AddScoped<ResolveResourceConnectionReferences>(provider =>
            provider.GetRequiredService<ResourceConnectionReferenceProvider>().ResolveAsync);
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, ResourceConnectionCapabilityStartupValidator>());
        services.TryAddScoped<ResourceConnectionSnapshots>();
        services.TryAddScoped<MongoResourceConnectionMutationProvider>();
        services.TryAddScoped<ReconcileConnectionsForResource>(provider => provider
            .GetRequiredService<MongoResourceConnectionMutationProvider>()
            .ReconcileAsync);
        services.TryAddScoped<LoadResourceConnectionCascadePlanning>(provider => provider
            .GetRequiredService<MongoResourceConnectionMutationProvider>()
            .ReadCascadePlanningAsync);
        services.TryAddScoped<CascadeConnectionsForResourceDeletion>(provider => provider
            .GetRequiredService<MongoResourceConnectionMutationProvider>()
            .CascadeAsync);
        services.TryAddScoped<MongoOpenSuspendedConnection>();
        services.TryAddScoped<MongoRestoreResourceConnections>();
        services.TryAddScoped<RestoreConnectionsForResource>(provider => provider
            .GetRequiredService<MongoRestoreResourceConnections>()
            .RestoreAsync);
        services.TryAddScoped<ResumeResourceConnection>(provider => provider
            .GetRequiredService<MongoOpenSuspendedConnection>()
            .ResumeAsync);
        services.TryAddScoped<MongoResourceDeletionConnections>();
        services.TryAddScoped<LoadResourceDeletionConnections>(provider => provider
            .GetRequiredService<MongoResourceDeletionConnections>()
            .LoadAsync);
        services.TryAddScoped<LoadResourceDeletionConfirmation>(provider => provider
            .GetRequiredService<MongoResourceDeletionConnections>()
            .ConfirmationAsync);
        services.TryAddScoped<MongoReadableConnectionNames>();
        services.TryAddScoped<LoadReadableConnectionNames>(provider => provider
            .GetRequiredService<MongoReadableConnectionNames>()
            .LoadAsync);
        services.TryAddScoped<MongoResourceConnectionReads>();
        services.TryAddScoped<LoadResourceConnection>(provider => provider
            .GetRequiredService<MongoResourceConnectionReads>()
            .LoadOneAsync);
        services.TryAddScoped<LoadResourceConnectionsPage>(provider => provider
            .GetRequiredService<MongoResourceConnectionReads>()
            .LoadPageAsync);
        services.TryAddScoped<LoadResourceGroupConnectionsPage>(provider => provider
            .GetRequiredService<MongoResourceConnectionReads>()
            .LoadGroupPageAsync);
        services.TryAddScoped<MongoBeginResourceConnectionDeletion>();
        services.TryAddScoped<MongoRecordResourceConnectionTarget>();
        services.TryAddScoped<MongoResourceConnectionTombstonePersistence>();
        services.TryAddScoped<RunMongoOutcomeTransaction<bool>>(provider => provider
            .GetRequiredService<MongoRunTransaction>()
            .InvokeOutcomeAsync);
        services.TryAddScoped<LoadResourceConnectionTombstone>(provider => provider
            .GetRequiredService<MongoResourceConnectionTombstonePersistence>()
            .LoadAsync);
        services.TryAddScoped<LoadResourceConnectionTombstoneRecoveryPage>(provider => provider
            .GetRequiredService<MongoResourceConnectionTombstonePersistence>()
            .LoadPageAsync);
        services.TryAddScoped<RecordResourceConnectionApply>(provider => provider
            .GetRequiredService<MongoRecordResourceConnectionTarget>()
            .RecordApplyAsync);
        services.TryAddScoped<RecordResourceConnectionCleanup>(provider => provider
            .GetRequiredService<MongoRecordResourceConnectionTarget>()
            .RecordCleanupAsync);
        services.TryAddScoped<RecordResourceConnectionReverificationFailure>(provider => provider
            .GetRequiredService<MongoRecordResourceConnectionTarget>()
            .RecordReverificationFailureAsync);
        services.TryAddScoped<RecordResourceConnectionCleanupVerificationFailure>(provider => provider
            .GetRequiredService<MongoRecordResourceConnectionTarget>()
            .RecordCleanupVerificationFailureAsync);
        services.TryAddScoped<PurgeResourceConnectionIfComplete>(provider => provider
            .GetRequiredService<MongoResourceConnectionTombstonePersistence>()
            .PurgeIfCompleteAsync);
        services.TryAddScoped<IResourceConnectionPolicyTarget, KubernetesResourceConnectionPolicyTarget>();
        services.TryAddScoped<ResourceConnectionReconciler>();
        services.TryAddScoped<MongoLoadResourceConnectionRecoveryPage>();
        services.TryAddScoped<LoadResourceConnectionRecoveryPage>(provider => provider
            .GetRequiredService<MongoLoadResourceConnectionRecoveryPage>()
            .InvokeAsync);
        services.TryAddScoped<ResourceConnectionRecoveryJob>();
        return services;
    }

    public static IServiceProvider ScheduleResourceConnectionRecurringJobs(this IServiceProvider services)
    {
        RecurringJob.AddOrUpdate<ResourceConnectionRecoveryJob>(
            "recover-resource-connections",
            job => job.RecoverAsync(CancellationToken.None),
            Cron.Minutely);
        return services;
    }

    public static IEndpointRouteBuilder MapResourceConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGroup("/resource-connections")
            .WithTags("ResourceConnections")
            .MapCreateResourceConnectionEndpoint()
            .MapGetResourceConnectionEndpointsEndpoint()
            .MapGetResourceConnectionEndpoint()
            .MapGetResourceConnectionsEndpoint()
            .MapDeleteResourceConnectionEndpoint();
        app.MapGroup("/resource-groups").WithTags("ResourceConnections").MapGetResourceGroupConnectionsEndpoint();
        return app;
    }
}
