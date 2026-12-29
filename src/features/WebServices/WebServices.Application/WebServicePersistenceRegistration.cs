// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.WebServices.Application.Changes;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Connections;
using Pole.Features.WebServices.Application.Declarations;
using Pole.Features.WebServices.Application.Deployments;
using Pole.Features.WebServices.Application.Lifecycle;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Application.Releases;
using Pole.Features.WebServices.Application.SourceDelivery;
using Pole.Features.WebServices.Application.Tokens;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application;

public static class WebServicePersistenceRegistration
{
    public static IServiceCollection AddWebServicePersistence(this IServiceCollection services)
    {
        services.TryAddSingleton(serviceProvider => serviceProvider
            .GetRequiredService<IMongoDatabase>()
            .GetCollection<WebService>("WebServices"));
        services.TryAddSingleton(serviceProvider => serviceProvider.GetRequiredService<IMongoDatabase>()
            .GetCollection<WebServiceRelease>("WebServiceReleases"));
        services.TryAddSingleton(serviceProvider => serviceProvider.GetRequiredService<IMongoDatabase>()
            .GetCollection<WebServiceDeploymentToken>("WebServiceDeploymentTokens"));
        services.AddScoped<IResourceConnectionDestinationCapability, MongoLoadWebServiceConnectionEndpoints>();
        services.AddScoped<IResourceConnectionDestinationNameCapability, MongoLoadWebServiceConnectionEndpoints>();
        services.AddCapability<MongoLoadWebServiceById, LoadWebServiceById>(x => x.InvokeAsync);
        services.AddCapability<MongoWebServiceExists, SourceBuildWebServiceExists>(x => x.InvokeAsync);
        services.AddCapability<MongoAdmitSourceBuildWebService, AdmitSourceBuildWebService>(x => x.InvokeAsync);
        services.AddCapability<MongoAdmitSourceBuildWebService, LoadSourceBuildTarget>(x => x.ReadAsync);
        services.AddCapability<MongoAdmitSourceBuildWebService, LoadWebServiceForSourceBuild>(x => x.LoadAsync);
        services.AddCapability<MongoLoadWebServicePage, LoadWebServicePage>(x => x.InvokeAsync);
        services.AddCapability<MongoLoadWebServiceReleaseHistory, LoadWebServiceReleaseHistory>(x => x.InvokeAsync);
        services.AddCapability<MongoWebServiceChangeReleases, ReadWebServiceReleases>(x => x.ReadAsync);
        services.AddCapability<MongoWebServiceChangeReleases, FindReleasedSourceBuilds>(x => x.FindBuildsAsync);
        services.AddCapability<MongoWebServiceChangeReleases, FindWebServiceChangeRelease>(x => x.FindAsync);
        services.AddCapability<MongoLoadSucceededWebServiceRelease, LoadSucceededWebServiceRelease>(x => x.InvokeAsync);
        services.AddCapability<MongoLoadWebServiceDeploymentSnapshot, LoadWebServiceDeploymentSnapshot>(x =>
            x.InvokeAsync);
        services.AddCapability<MongoLoadWebServiceForCommand, LoadWebServiceByName>(x => x.LoadAsync);
        services.AddCapability<MongoLoadWebServiceForCommand, ReloadWebService>(x => x.ReloadAsync);
        services.AddCapability<MongoBindAdoptedWebServicePlacement, BindAdoptedWebServicePlacement>(x => x.InvokeAsync);
        services.AddCapability<MongoPersistCreatedWebService, PersistCreatedWebService>(x => x.InvokeAsync);
        services.AddCapability<MongoPersistUpdatedWebService, PersistUpdatedWebServiceOutcome>(x =>
            x.InvokeOutcomeAsync);
        services.AddCapability<MongoPersistUpdatedWebService, PersistWebServiceHostnameAttachment>(x =>
            x.PersistHostnameAsync);
        services.AddCapability<MongoPersistUpdatedWebService, PersistWebServiceArtifactPromotion>(x =>
            x.PersistArtifactAsync);
        services.AddCapability<MongoPersistCurrentWebServiceRelease, PersistCurrentWebServiceRelease>(x =>
            x.InvokeAsync);
        services.AddCapability<MongoBeginWebServiceDeletion, BeginWebServiceDeletionOutcome>(x => x.InvokeOutcomeAsync);
        services.AddCapability<WebServiceDeletionWorkflow, ApplyWebServiceDeletion>(x => x.ExecuteAsync);
        services.AddCapability<MongoFinalizeWebServiceDeletion, FinalizeWebServiceDeletion>(x => x.InvokeAsync);
        services.AddCapability<MongoCompleteWebServiceDeployment, CompleteWebServiceDeployment>(x => x.InvokeAsync);
        services.AddCapability<MongoLoadWebServiceDeploymentTokenByHash, LoadWebServiceDeploymentTokenByHash>(x =>
            x.InvokeAsync);
        services.AddCapability<MongoPersistIssuedWebServiceDeploymentToken, PersistIssuedWebServiceDeploymentToken>(x =>
            x.InvokeAsync);
        services.AddCapability<MongoLoadWebServiceDeploymentTokens, LoadWebServiceDeploymentTokens>(x => x.InvokeAsync);
        services.AddCapability<MongoRevokeWebServiceDeploymentToken, RevokeWebServiceDeploymentTokenOutcome>(x =>
            x.InvokeOutcomeAsync);
        services.AddCapability<MongoTouchWebServiceDeploymentToken, TouchWebServiceDeploymentToken>(x => x.InvokeAsync);
        services.AddScoped<WebServicePlanningReader>();
        services.AddScoped<WebServiceDeclarationPlanner>();
        services.AddScoped<WebServiceDeclarationFences>();
        services.AddScoped<WebServiceDeclarationReferences>();
        services.AddScoped<WebServiceDeclarationExecution>();
        services.AddScoped<WebServiceDeclarationAdoption>();
        services.AddScoped<WebServiceDeclarationLifecycle>();
        services.AddScoped<DeclarativeWebServiceProvider>();
        services.AddScoped<IDeclarativeResourceProvider>(provider =>
            provider.GetRequiredService<DeclarativeWebServiceProvider>());
        services.AddScoped<IDeclarativeResourceLifecycleProvider>(provider =>
            provider.GetRequiredService<DeclarativeWebServiceProvider>());
        services.AddScoped<IDeclarativeLifecycleDependencyProvider>(provider =>
            provider.GetRequiredService<DeclarativeWebServiceProvider>());
        services.AddScoped<IDeclarativeAdoptionPreviewProvider>(provider =>
            provider.GetRequiredService<DeclarativeWebServiceProvider>());
        services.AddScoped<IDeclarativePreviewReferenceProvider>(provider =>
            provider.GetRequiredService<DeclarativeWebServiceProvider>());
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
