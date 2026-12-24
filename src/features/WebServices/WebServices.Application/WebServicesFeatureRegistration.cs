// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pole.ASP.Helpers;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Domains.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Realtime.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Search.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Primitives;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Connections;
using Pole.Features.WebServices.Application.Deployments;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Endpoints.Deployments;
using Pole.Features.WebServices.Application.Endpoints.Deployments.Hostnames;
using Pole.Features.WebServices.Application.Endpoints.Releases;
using Pole.Features.WebServices.Application.Hostnames;
using Pole.Features.WebServices.Application.Kubernetes;
using Pole.Features.WebServices.Application.Lifecycle;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Application.Search;
using Pole.Features.WebServices.Domain;
using Pole.Workloads;

namespace Pole.Features.WebServices.Application;

public static class WebServicesFeatureRegistration
{
    /// <summary>
    ///     The feature's permissions and how the Mediator finds the group of a targeted web service, also by its
    ///     resource type for a Secret binding that names the service as its consumer, and which connections an update
    ///     or a rollback starts to use.
    /// </summary>
    public static IServiceCollection AddWebServicesAuthorization(this IServiceCollection services) => services
        .AddTenantPermissions(WebServicesPermissions.Set)
        .AddResourceGroupLocator<WebService, WebServiceGroupLocator>(
            WebServiceGroupLocator.NotFound,
            new NamedResourceType(
                WebServiceResourceDeployment.ResourceType.Value,
                WebServicesPermissions.Read,
                WebServicesPermissions.Write))
        .AddStoredResourceTargets<UpdateWebServiceRequest, UpdateWebServiceTargets>()
        .AddStoredResourceTargets<RollbackWebServiceRequest, RollbackWebServiceTargets>();

    public static IServiceCollection AddWebServicesFeature(this IServiceCollection services)
    {
        services.AddWebServicesAuthorization();
        services.AddSingleton(
            new SecretDeclarationConsumer(
                "WebService",
                WebServiceResourceDeployment.ResourceType,
                SecretBindingUsage.Runtime,
                SecretConsumerProjectionPolicy.RuntimeBindings,
                SecretConsumerPlacementRequirement.LiveDeployments,
                SecretConsumerValueAccess.ProjectionOnly));
        services.AddSingleton(RealtimeTopic.GroupScoped<WebService>("web-services", WebServicesPermissions.Read));
        services.AddSingleton<SearchSourceType>(WebServiceSearchProjection.SourceType);
        services.AddSingleton(WebServiceAudit.Actions);
        services.AddWebServicePersistence();
        services.AddScoped<IHostnameBindingWorkloadCapability, WebServiceHostnameAttachmentCapability>();
        services.AddSingleton(
            new ResourceConnectionDeclarationKind("WebService", WebServiceResourceDeployment.ResourceType));
        services.AddSingleton(new ResourceConnectionSourceCapability(WebServiceResourceDeployment.ResourceType));
        services.AddSingleton(new BindableTelemetryResource(WebServiceResourceDeployment.ResourceType, "WebService"));
        services.TryAddSingleton<WebServiceCountQuota>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Quota, WebServiceCountQuota>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IQuotaProfile, WebServiceQuotaProfile>());
        services.AddOutcomeTransaction<AddWebServiceDeploymentHostnameOutcome>();
        services.AddOutcomeTransaction<DeleteWebServiceDeploymentHostnameOutcome>();
        services.AddOutcomeTransaction<RedeployWebServiceOutcome>();
        services.AddOutcomeTransaction<UpdateWebServiceImageTagOutcome>();
        services.AddOutcomeTransaction<UpdateWebServiceOutcome>();
        services.AddOutcomeTransaction<UpdateWebServiceDeploymentOutcome>();
        services.AddOutcomeTransaction<RetryWebServiceDeploymentOutcome>();
        services.AddOutcomeTransaction<Endpoints.DeploymentTokens.CreateWebServiceDeploymentTokenOutcome>();
        services.AddOutcomeTransaction<Endpoints.DeploymentTokens.RevokeWebServiceDeploymentTokenOutcome>();
        services.AddOutcomeTransaction<FinalizeWebServiceDeletionOutcome>();
        services.AddOutcomeTransaction<CompleteWebServiceDeploymentOutcome>();
        services.TryAddScoped<WebServiceSourceBuildDeploymentService>();
        services.TryAddScoped<DeploySourceBuildWebService>(serviceProvider =>
            serviceProvider.GetRequiredService<WebServiceSourceBuildDeploymentService>().DeployAsync);
        services.AddOutcomeTransaction<DeploySourceBuildWebServiceOutcome>();
        services.TryAddScoped<WebServiceResourceDeploymentAdapter>();
        services.TryAddScoped<WebServiceResourceDeploymentObserver>();
        services.AddScoped<ISecretConsumerRolloutObserver, WebServiceSecretRolloutObserver>();
        services.TryAddScoped<WebServiceResourceDeploymentChangeSource>();
        services.AddSingleton(
            ResourceDeploymentObserverDescriptor
                .Create<WebServiceResourceDeploymentObserver, WebServiceResourceDeploymentChangeSource>(
                    WebServiceResourceDeployment.ResourceType));
        services.AddSingleton(WebServiceResourceDeploymentAdapterRegistration.Descriptor);
        services.AddSingleton(WebServiceIngressPolicyDefinitions.Public);
        services.AddSingleton<ResourceIngressPolicyDefinition>(WebServiceIngressPolicyDefinitions.Http01);
        return services;
    }

    private static void AddOutcomeTransaction<TOutcome>(this IServiceCollection services)
        where TOutcome : notnull
    {
        services.TryAddScoped<RunMongoOutcomeTransaction<TOutcome>>(serviceProvider => serviceProvider
            .GetRequiredService<MongoRunTransaction>()
            .InvokeOutcomeAsync);
    }
}
