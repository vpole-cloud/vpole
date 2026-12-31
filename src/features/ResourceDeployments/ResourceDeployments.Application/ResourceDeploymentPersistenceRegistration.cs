// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.ResourceDeployments.Application.Admission;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Application.Creation;
using Pole.Features.ResourceDeployments.Application.Endpoints;
using Pole.Features.ResourceDeployments.Application.Finalization;
using Pole.Features.ResourceDeployments.Application.Observation;
using Pole.Features.ResourceDeployments.Application.Placements;
using Pole.Features.ResourceDeployments.Application.Planning;
using Pole.Features.ResourceDeployments.Application.Queries;
using Pole.Features.ResourceDeployments.Application.Reconciliation;
using Pole.Features.ResourceDeployments.Application.Requests;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceDeployments.Domain.Observation;
using Pole.ResultType;

namespace Pole.Features.ResourceDeployments.Application;

internal static class ResourceDeploymentPersistenceRegistration
{
    internal static IServiceCollection AddResourceDeploymentPersistence(this IServiceCollection services)
    {
        services.TryAddScoped<ResourceDeploymentIsolationProjection>();
        services.TryAddScoped<ResourceDeploymentConnectionGuard>();
        services.TryAddScoped<ResourceDeploymentComputeSelection>();
        services.TryAddScoped<PlacementProfileSelector>();
        services.TryAddScoped<SelectPlacementCompute>(provider =>
            provider.GetRequiredService<PlacementProfileSelector>().SelectComputeAsync);
        services.TryAddScoped<SelectPlacementStorage>(provider =>
            provider.GetRequiredService<PlacementProfileSelector>().SelectStorageAsync);
        services.TryAddSingleton(serviceProvider => serviceProvider.GetRequiredService<IMongoDatabase>()
            .GetCollection<ObservationControlDocument>(MongoResourceDeploymentObservationStore.ControlsCollection));
        services.TryAddSingleton(serviceProvider => serviceProvider.GetRequiredService<IMongoDatabase>()
            .GetCollection<ObservationDemandDocument>(MongoResourceDeploymentObservationStore.DemandsCollection));
        services.TryAddSingleton(serviceProvider => serviceProvider.GetRequiredService<IMongoDatabase>()
            .GetCollection<ObservationSnapshotDocument>(MongoResourceDeploymentObservationStore.SnapshotsCollection));
        services.TryAddSingleton(serviceProvider => serviceProvider.GetRequiredService<IMongoDatabase>()
            .GetCollection<ResourceDeployment>("ResourceDeployments"));
        services.TryAddSingleton<RunMongoOutcomeTransaction<long>>(serviceProvider =>
            serviceProvider.GetRequiredService<MongoRunTransaction>().InvokeOutcomeAsync);
        services.TryAddSingleton<RunMongoOutcomeTransaction<Unit>>(serviceProvider =>
            serviceProvider.GetRequiredService<MongoRunTransaction>().InvokeOutcomeAsync);
        services.TryAddSingleton<RunMongoOutcomeTransaction<RetryResourceDeploymentOutcome>>(serviceProvider =>
            serviceProvider.GetRequiredService<MongoRunTransaction>().InvokeOutcomeAsync);

        AddCapability<MongoResourceDeploymentPlanningSnapshots, LoadResourceDeploymentPlanningSnapshot>(
            services,
            implementation => implementation.ReadAsync);
        AddCapability<MongoResourceDeploymentPlanningSnapshots, FenceResourceDeploymentPlanningSnapshot>(
            services,
            implementation => implementation.FenceAsync);
        AddCapability<SinglePlacementReader, LoadSinglePlacement>(services, implementation => implementation.LoadAsync);
        AddCapability<MongoCreateResourceDeployment, CreateResourceDeployment>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoRetainProjectionPlacement, RetainProjectionPlacement>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoCreateResourceDeploymentSet, CreateResourceDeploymentSet>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoRequestResourceDeploymentApply, RequestResourceDeploymentApply>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoRequestResourceDeploymentDeletion, RequestResourceDeploymentDeletion>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoRequestExactResourceDeploymentApply, RequestExactResourceDeploymentApply>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoRequestExactResourceDeploymentDeletion, RequestExactResourceDeploymentDeletion>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoRequestResourceDeploymentSetApply, RequestResourceDeploymentSetApply>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoRequestResourceDeploymentSetDeletion, RequestResourceDeploymentSetDeletion>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoAdvanceResourceDeploymentRevision, AdvanceResourceDeploymentRevision>(
            services,
            implementation => implementation.InvokeAsync);

        AddCapability<MongoLoadResourceDeployment, LoadResourceDeployment>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoLoadResourceDeployments, LoadResourceDeployments>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoLoadResourceDeploymentStates, LoadResourceDeploymentStates>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoLoadResourceDeploymentSet, LoadResourceDeploymentSet>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoLoadVisibleResourceDeploymentSet, LoadVisibleResourceDeploymentSet>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoLoadResourceDeploymentConnectionPlacements, LoadResourceDeploymentConnectionPlacements>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoLoadExactResourceDeployment, LoadExactResourceDeployment>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoLoadResourceDeploymentAccessPlacement, LoadExactResourceDeploymentAccessPlacement>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoLoadPolicyDeployment, LoadPolicyDeployment>(
            services,
            implementation => implementation.InvokeAsync);
        services.TryAddSingleton<MongoLoadResourceDeploymentRuntimePlacement>();
        services.TryAddSingleton<LoadExactResourceDeploymentRuntimePlacement>(serviceProvider =>
            serviceProvider.GetRequiredService<MongoLoadResourceDeploymentRuntimePlacement>().LoadExactAsync);
        services.TryAddSingleton<LoadResourceDeploymentRuntimePlacements>(serviceProvider =>
            serviceProvider.GetRequiredService<MongoLoadResourceDeploymentRuntimePlacement>().LoadForResourcesAsync);
        services.TryAddSingleton<LoadResourceDeploymentTargetIds>(serviceProvider =>
            serviceProvider.GetRequiredService<MongoLoadResourceDeploymentRuntimePlacement>().LoadTargetIdsAsync);
        AddCapability<MongoLoadResourceDeploymentSets, LoadResourceDeploymentSets>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoLoadCurrentResourceDeploymentCompute, LoadCurrentResourceDeploymentCompute>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoAdmitResourceDeploymentReferences, AdmitResourceDeploymentReferences>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoEnsureProfileUnreferenced, EnsureComputeProfileUnreferenced>(
            services,
            implementation => implementation.ComputeAsync);
        AddCapability<MongoEnsureProfileUnreferenced, EnsureStorageProfileUnreferenced>(
            services,
            implementation => implementation.StorageAsync);
        AddCapability<MongoCountProfileUsage, CountComputeProfileUsage>(
            services,
            implementation => implementation.ComputeAsync);
        AddCapability<MongoCountProfileUsage, CountStorageProfileUsage>(
            services,
            implementation => implementation.StorageAsync);
        AddCapability<MongoEnsureProfileTargetsUnreferenced, EnsureComputeProfileTargetsUnreferenced>(
            services,
            implementation => implementation.ComputeAsync);
        AddCapability<MongoEnsureProfileTargetsUnreferenced, EnsureStorageProfileTargetsUnreferenced>(
            services,
            implementation => implementation.StorageAsync);
        AddCapability<MongoEnsureNoUnfinishedResourceGroupDeployments, EnsureNoUnfinishedResourceGroupDeployments>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoEnsureNoUnfinishedIsolationScopeDeployments, EnsureNoUnfinishedIsolationScopeDeployments>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoGetResourceDeploymentFinalizationReadiness, GetResourceDeploymentFinalizationReadiness>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoPurgeDeletedResourceDeployments, PurgeDeletedResourceDeployments>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<MongoGetExactResourceDeploymentFinalizationReadiness,
            GetExactResourceDeploymentFinalizationReadiness>(services, implementation => implementation.InvokeAsync);
        AddCapability<MongoPurgeExactDeletedResourceDeployment, PurgeExactDeletedResourceDeployment>(
            services,
            implementation => implementation.InvokeAsync);

        AddCapability<ClaimResourceDeploymentOperation, ClaimResourceDeployment>(
            services,
            implementation => implementation.InvokeAsync);
        services.TryAddScoped<ResourceDeploymentCompletionPersistence>();
        AddCapability<PersistResourceDeploymentSuccessOperation, PersistResourceDeploymentSuccess>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<PersistResourceDeploymentFailureOperation, PersistResourceDeploymentFailure>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<LoadResourceDeploymentRecoveryCandidatesOperation, LoadResourceDeploymentRecoveryCandidates>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<RecoverResourceDeploymentOperation, RecoverResourceDeployment>(
            services,
            implementation => implementation.InvokeAsync);
        AddCapability<ResourceDeploymentWakePersistence, WakeResourceDeploymentsForRuntimeCell>(
            services,
            implementation => implementation.WakeAsync);
        AddCapability<ResourceDeploymentRetryPersistence, RetryResourceDeployment>(
            services,
            implementation => implementation.RetryAsync);
        return services;
    }

    private static void AddCapability<TImplementation, TDelegate>(
        IServiceCollection services,
        Func<TImplementation, TDelegate> bind)
        where TImplementation : class
        where TDelegate : Delegate
    {
        services.AddScoped<TImplementation>();
        services.AddScoped(serviceProvider => bind(serviceProvider.GetRequiredService<TImplementation>()));
    }
}
