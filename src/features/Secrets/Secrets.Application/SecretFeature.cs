// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Hangfire;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Realtime.Contracts;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Endpoints;
using Pole.Features.Secrets.Application.Managed;
using Pole.Features.Secrets.Application.Projections;
using Pole.Features.Secrets.Application.References;
using Pole.Features.Secrets.Application.Secrets;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application;

public static class SecretFeature
{
    public static void ValidateSecretConsumerContributions(this IServiceProvider services)
    {
        using var scope = services.CreateScope();
        _ = scope.ServiceProvider.GetRequiredService<SecretBindingConsumerCatalog>();
    }

    /// <summary>
    ///     The feature's permissions, how the Mediator finds the group of a targeted Secret (also by its resource type,
    ///     for other features' multi-resource operations) and the stored targets of binding changes: the consumer of a
    ///     detached binding and the managed-binding permission.
    /// </summary>
    public static IServiceCollection AddSecretsAuthorization(this IServiceCollection services) => services
        .AddTenantPermissions(SecretsPermissions.Set)
        .AddResourceGroupLocator<Secret, SecretGroupLocator>(
            SecretGroupLocator.NotFound,
            new NamedResourceType(
                SecretResource.Type.Value,
                SecretsPermissions.Read,
                SecretsPermissions.Write,
                "Secret"))
        .AddStoredResourceTargets<BindSecretRequest, BindSecretTargets>()
        .AddStoredResourceTargets<DetachSecretBindingRequest, DetachSecretBindingTargets>()
        .AddSecretCommandAuthorization();

    public static IServiceCollection AddSecretsFeature(this IServiceCollection services)
    {
        services.AddSecretsAuthorization();
        services.AddSingleton(RealtimeTopic.GroupScoped<Secret>("secrets", SecretsPermissions.Read));
        services.AddSingleton(SecretAudit.Actions);
        services.AddSecretPersistence();
        services.AddSecretCommands();
        services.AddScoped<ConsumerSecretReferenceAdmission>();
        services.AddScoped<AdmitConsumerSecretReferences>(sp =>
            sp.GetRequiredService<ConsumerSecretReferenceAdmission>().InvokeAsync);
        services.AddScoped<ConsumerSecretProjectionResolver>();
        services.AddScoped<EnsureConsumerSecretProjections>(sp =>
            sp.GetRequiredService<ConsumerSecretProjectionResolver>().InvokeAsync);
        services.AddScoped<EnvelopePrepareManagedSecret>();
        services.AddScoped<PrepareManagedSecret>(sp =>
            sp.GetRequiredService<EnvelopePrepareManagedSecret>().InvokeAsync);
        services.AddScoped<EnvelopeReadManagedSecretKey>();
        services.AddScoped<ReadManagedSecretKey>(sp =>
            sp.GetRequiredService<EnvelopeReadManagedSecretKey>().InvokeAsync);
        services.AddScoped<EnvelopeReadManagedSecret>();
        services.AddScoped<ReadManagedSecret>(sp => sp.GetRequiredService<EnvelopeReadManagedSecret>().InvokeAsync);
        services.AddScoped<ReconcileManagedSecretProjection>();
        services.AddScoped<EnsureManagedSecretProjection>(sp =>
            sp.GetRequiredService<ReconcileManagedSecretProjection>().InvokeAsync);
        services.AddScoped<SecretProjectionReconciler>();
        services.AddScoped<SecretProjectionRecoveryJob>();
        services.AddScoped<SecretKeyRetirementReconciler>();
        services.AddScoped<MongoReleaseRetainedSecretKeys>();
        services.AddScoped<ReleaseRetainedSecretKeys>(sp =>
            sp.GetRequiredService<MongoReleaseRetainedSecretKeys>().InvokeAsync);
        services.AddScoped<ISecretProjectionTarget, KubernetesSecretProjectionTarget>();
        return services;
    }

    public static IServiceProvider ScheduleSecretProjectionRecurringJobs(this IServiceProvider services)
    {
        RecurringJob.AddOrUpdate<SecretProjectionRecoveryJob>(
            "reconcile-secret-projections",
            job => job.RecoverAsync(CancellationToken.None),
            Cron.Minutely);
        return services;
    }

    public static IEndpointRouteBuilder MapSecretEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGroup("/secrets")
            .WithTags("Secrets")
            .MapCreateSecretEndpoint()
            .MapListSecretsEndpoint()
            .MapGetSecretEndpoint()
            .MapRotateSecretEndpoint()
            .MapDeleteSecretEndpoint()
            .MapBindSecretEndpoint()
            .MapDetachSecretBindingEndpoint()
            .MapGetSecretUsageEndpoint()
            .MapGetSecretProjectionsEndpoint();
        // Not under /secrets: "bindings" is also a valid name of a Secret.
        app.MapGroup("/secret-bindings").WithTags("Secrets").MapListConsumerSecretBindingsEndpoint();

        return app;
    }
}
