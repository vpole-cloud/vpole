// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Pole.ASP.Helpers;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Declarations;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Domain;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Primitives;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.Functions.Application;

public static class FunctionAppApplicationRegistration
{
    /// <summary>
    ///     The feature's permissions and how the Mediator finds the group of a targeted function app, also by its
    ///     resource type for a Secret binding that names the app as its consumer.
    /// </summary>
    public static IServiceCollection AddFunctionsAuthorization(this IServiceCollection services) => services
        .AddTenantPermissions(FunctionsPermissions.Set)
        .AddResourceGroupLocator<FunctionApp, FunctionAppGroupLocator>(
            FunctionAppGroupLocator.NotFound,
            FunctionAppGroupLocator.Named);

    public static IServiceCollection AddFunctionAppsFeature(this IServiceCollection services)
    {
        services.AddFunctionsAuthorization();
        services.AddFunctionAppPersistence();
        services.TryAddEnumerable(
            ServiceDescriptor
                .Singleton<IValidateOptions<FunctionPublicAddressOptions>, FunctionPublicAddressOptionsValidator>());
        services.AddOptions<FunctionPublicAddressOptions>()
            .BindConfiguration(FunctionPublicAddressOptions.SectionName)
            .ValidateOnStart();
        services.TryAddSingleton<FunctionPublicAddress>();
        services.AddScoped<FunctionCommandTransaction>();
        services.AddScoped<FunctionReferenceResolver>();
        services.AddScoped<ChangeableFunctionApps>();
        services.AddScoped<FunctionProvisioning>();
        services.AddScoped<DescribeFunctionRevisions>();
        services.AddScoped<FunctionDeclarationPlanning>();
        services.AddScoped<FunctionDeclarationReferences>();
        services.AddScoped<FunctionDeclarationExecution>();
        services.AddScoped<FunctionDeclarationLifecycle>();
        services.AddScoped<FunctionDeclarationAdoption>();
        services.AddScoped<DeclarativeFunctionProvider>();
        services.AddScoped<IDeclarativeResourceProvider>(provider =>
            provider.GetRequiredService<DeclarativeFunctionProvider>());
        services.AddScoped<IDeclarativeResourceLifecycleProvider>(provider =>
            provider.GetRequiredService<DeclarativeFunctionProvider>());
        services.AddScoped<IDeclarativeLifecycleDependencyProvider>(provider =>
            provider.GetRequiredService<DeclarativeFunctionProvider>());
        services.AddScoped<IDeclarativePreviewReferenceProvider>(provider =>
            provider.GetRequiredService<DeclarativeFunctionProvider>());
        services.AddScoped<IDeclarativeAdoptionPreviewProvider>(provider =>
            provider.GetRequiredService<DeclarativeFunctionProvider>());
        services.AddSingleton(
            new SecretDeclarationConsumer(
                "FunctionApp",
                FunctionResourceDeployment.ResourceType,
                SecretBindingUsage.Runtime,
                SecretConsumerProjectionPolicy.RuntimeBindings,
                SecretConsumerPlacementRequirement.LiveDeployments,
                SecretConsumerValueAccess.ProjectionOnly));
        services.AddSingleton(new ResourceConnectionSourceCapability(FunctionResourceDeployment.ResourceType));
        services.AddSingleton(FunctionTelemetry.Resource);
        services.AddSingleton(FunctionAudit.Actions);
        services.TryAddSingleton<FunctionAppCountQuota>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Quota, FunctionAppCountQuota>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IQuotaProfile, FunctionAppQuotaProfile>());
        services.TryAddScoped<MongoFunctionRevisionLifecycleStore>();
        services.TryAddScoped<MongoMarkFunctionRevisionReady>();
        services.TryAddScoped<MarkFunctionRevisionReady>(serviceProvider => serviceProvider
            .GetRequiredService<MongoMarkFunctionRevisionReady>()
            .InvokeAsync);
        services.TryAddScoped<MongoPromoteFunctionRevision>();
        services.TryAddScoped<PromoteFunctionRevision>(serviceProvider => serviceProvider
            .GetRequiredService<MongoPromoteFunctionRevision>()
            .InvokeAsync);
        services.TryAddScoped<MongoFailFunctionRevision>();
        services.TryAddScoped<FailFunctionRevision>(serviceProvider => serviceProvider
            .GetRequiredService<MongoFailFunctionRevision>()
            .InvokeAsync);
        services.TryAddScoped<MongoRecordFunctionRevisionStartFailure>();
        services.TryAddScoped<RecordFunctionRevisionStartFailure>(serviceProvider => serviceProvider
            .GetRequiredService<MongoRecordFunctionRevisionStartFailure>()
            .InvokeAsync);
        services.TryAddScoped<MongoRetireFunctionRevision>();
        services.TryAddScoped<RetireFunctionRevision>(serviceProvider => serviceProvider
            .GetRequiredService<MongoRetireFunctionRevision>()
            .InvokeAsync);
        return services;
    }
}
