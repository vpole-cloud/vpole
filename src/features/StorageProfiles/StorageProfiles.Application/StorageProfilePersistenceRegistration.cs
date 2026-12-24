// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.StorageProfiles.Application.Auditing;
using Pole.Features.StorageProfiles.Application.Catalog;
using Pole.Features.StorageProfiles.Application.Endpoints;
using Pole.Features.StorageProfiles.Application.Resolution;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.StorageProfiles.Domain;

namespace Pole.Features.StorageProfiles.Application;

public static class StorageProfilePersistenceRegistration
{
    private const string CollectionName = "StorageProfiles";

    /// <summary>
    ///     Registers the catalog persistence and its platform audit actions. The host must also add the Audit
    ///     feature, whose append contract the catalog writes use.
    /// </summary>
    public static IServiceCollection AddStorageProfilePersistence(this IServiceCollection services)
    {
        services.AddSingleton(StorageProfileAudit.Actions);
        services.TryAddSingleton(serviceProvider =>
            serviceProvider.GetRequiredService<IMongoDatabase>().GetCollection<StorageProfile>(CollectionName));

        services.AddCapability<MongoCheckStorageProfileSize, CheckStorageProfileSize>(implementation =>
            implementation.InvokeAsync);
        services.AddCapability<MongoDescribeStorageProfile, DescribeStorageProfile>(implementation =>
            implementation.InvokeAsync);
        services.AddCapability<MongoFindStorageProfileId, FindStorageProfileId>(implementation =>
            implementation.InvokeAsync);
        services.AddCapability<MongoLoadStorageProfileById, LoadStorageProfileById>(implementation =>
            implementation.InvokeAsync);
        services.AddCapability<MongoLoadStorageProfiles, LoadStorageProfiles>(implementation =>
            implementation.InvokeAsync);
        services.AddCapability<MongoLoadAvailableStorageProfiles, LoadAvailableStorageProfiles>(implementation =>
            implementation.InvokeAsync);
        services.AddCapability<MongoPersistCreatedStorageProfile, PersistCreatedStorageProfile>(implementation =>
            implementation.InvokeAsync);
        services.AddCapability<MongoPersistUpdatedStorageProfile, PersistUpdatedStorageProfile>(implementation =>
            implementation.InvokeAsync);
        services.AddCapability<MongoDeleteStorageProfile, DeleteStorageProfile>(implementation =>
            implementation.InvokeAsync);
        services.AddCapability<MongoResolveStorageProfile, ResolveStorageProfile>(implementation =>
            implementation.InvokeAsync);
        services.AddCapability<StorageProfileChooser, ChooseStorageProfile>(implementation =>
            implementation.ChooseAsync);
        services.AddCapability<MongoFenceStorageProfileResolution, FenceStorageProfileResolution>(implementation =>
            implementation.InvokeAsync);

        services.TryAddSingleton<RunMongoOutcomeTransaction<PersistCreatedStorageProfileOutcome>>(serviceProvider =>
            serviceProvider.GetRequiredService<MongoRunTransaction>().InvokeOutcomeAsync);
        services.TryAddSingleton<RunMongoOutcomeTransaction<PersistUpdatedStorageProfileOutcome>>(serviceProvider =>
            serviceProvider.GetRequiredService<MongoRunTransaction>().InvokeOutcomeAsync);
        services.TryAddSingleton<RunMongoOutcomeTransaction<DeleteStorageProfileOutcome>>(serviceProvider =>
            serviceProvider.GetRequiredService<MongoRunTransaction>().InvokeOutcomeAsync);
        return services;
    }

    private static void AddCapability<TImplementation, TDelegate>(
        this IServiceCollection services,
        Func<TImplementation, TDelegate> bind)
        where TImplementation : class
        where TDelegate : Delegate
    {
        services.AddScoped<TImplementation>();
        services.AddScoped(serviceProvider => bind(serviceProvider.GetRequiredService<TImplementation>()));
    }
}
