// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Pole.Features.Core.Multitenancy;
using Pole.Multitenancy.Primitives;

namespace Pole.ASP.Helpers;

public static class TenantPermissionServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Declares a feature's permissions. The catalog validates every set when the host starts.</summary>
        public IServiceCollection AddTenantPermissions(TenantPermissionSet permissions)
        {
            // Registering the same feature twice is harmless; two different sets in one namespace are not.
            if (!services.Any(descriptor => descriptor.ServiceType == typeof(TenantPermissionSet) &&
                    ReferenceEquals(descriptor.ImplementationInstance, permissions)))
                services.AddSingleton(permissions);
            return services.AddTenantPermissionCatalog();
        }

        /// <summary>
        ///     Registers how the Mediator finds the group of a <typeparamref name="TResource" /> that operations
        ///     target, and the feature's 404 for a missing or hidden one. Register it with the permission set.
        ///     <paramref name="named" /> also registers the type under a stable name with its read and write
        ///     permissions, for additional targets whose type the request names (such as a secret consumer). A locator that
        ///     implements <see cref="IResourceNameLocator{TResource}" /> also serves operations that name the resource.
        ///     <paramref name="isResourceGroup" /> marks the resource group itself, for creations that name their group.
        /// </summary>
        public IServiceCollection AddResourceGroupLocator<TResource, TLocator>(
            ResourceNotFoundProblem notFound,
            NamedResourceType? named = null,
            bool isResourceGroup = false)
            where TResource : ITenantOwned
            where TLocator : class, IResourceGroupLocator<TResource>
        {
            ArgumentNullException.ThrowIfNull(notFound);
            services.TryAddScoped<IResourceGroupLocator<TResource>, TLocator>();
            if (services.ExistingLocator(typeof(TResource), multiGroup: false) is null)
                services.AddSingleton(
                    new ResourceGroupLocatorRegistration(
                        typeof(TResource),
                        notFound,
                        static (
                                provider, scope,
                                resourceId, cancellationToken) =>
                            provider.GetRequiredService<IResourceGroupLocator<TResource>>()
                                .LocateAsync(scope, resourceId, cancellationToken),
                        named,
                        LocateByName: typeof(IResourceNameLocator<TResource>).IsAssignableFrom(typeof(TLocator))
                            ? static (
                                    provider, scope,
                                    name, cancellationToken) =>
                                ((IResourceNameLocator<TResource>)provider
                                    .GetRequiredService<IResourceGroupLocator<TResource>>()).LocateByNameAsync(
                                    scope,
                                    name,
                                    cancellationToken)
                            : null,
                        IsResourceGroup: isResourceGroup));
            return services.AddTenantPermissionCatalog();
        }

        /// <summary>
        ///     Registers how the Mediator finds the groups of a <typeparamref name="TResource" /> that belongs to several
        ///     groups at once, and the feature's 404 for a missing one or one with a hidden group. An operation on it is
        ///     authorized only when the caller holds the permission in every group. Register it with the permission set.
        ///     <paramref name="named" /> lets another feature target it by its stable type name. A locator that implements
        ///     <see cref="IMultiGroupResourceNameLocator{TResource}" /> also serves operations that name the resource.
        /// </summary>
        public IServiceCollection AddMultiGroupResourceLocator<TResource, TLocator>(
            ResourceNotFoundProblem notFound,
            NamedResourceType? named = null)
            where TResource : ITenantOwned
            where TLocator : class, IMultiGroupResourceLocator<TResource>
        {
            ArgumentNullException.ThrowIfNull(notFound);
            services.TryAddScoped<IMultiGroupResourceLocator<TResource>, TLocator>();
            if (services.ExistingLocator(typeof(TResource), multiGroup: true) is null)
                services.AddSingleton(
                    new ResourceGroupLocatorRegistration(
                        typeof(TResource),
                        notFound,
                        static async (
                                provider, scope,
                                resourceId, cancellationToken) =>
                            (await provider.GetRequiredService<IMultiGroupResourceLocator<TResource>>()
                                .LocateAsync(scope, resourceId, cancellationToken)) is [var primary, ..]
                                ? primary
                                : null,
                        named,
                        LocateAll: static (
                                provider, scope,
                                resourceId, cancellationToken) =>
                            provider.GetRequiredService<IMultiGroupResourceLocator<TResource>>()
                                .LocateAsync(scope, resourceId, cancellationToken),
                        LocateAllByName:
                        typeof(IMultiGroupResourceNameLocator<TResource>).IsAssignableFrom(typeof(TLocator))
                            ? static (
                                    provider, scope,
                                    name, cancellationToken) =>
                                ((IMultiGroupResourceNameLocator<TResource>)provider
                                    .GetRequiredService<IMultiGroupResourceLocator<TResource>>()).LocateByNameAsync(
                                    scope,
                                    name,
                                    cancellationToken)
                            : null));
            return services.AddTenantPermissionCatalog();
        }

        /// <summary>
        ///     The locator already registered for <paramref name="resourceType" />, if any. Registering the same kind again
        ///     is harmless; a resource registered with one group and with several groups is a configuration error, because
        ///     the second registration would be ignored and the resource authorized in the wrong groups.
        /// </summary>
        private ResourceGroupLocatorRegistration? ExistingLocator(Type resourceType, bool multiGroup)
        {
            var existing = services
                .Where(descriptor => descriptor.ServiceType == typeof(ResourceGroupLocatorRegistration))
                .Select(descriptor => descriptor.ImplementationInstance)
                .OfType<ResourceGroupLocatorRegistration>()
                .FirstOrDefault(registration => registration.ResourceType == resourceType);
            if (existing is not null && existing.LocateAll is not null != multiGroup)
                throw new InvalidOperationException(
                    $"{resourceType.Name} already has a {(multiGroup ? "single-group" : "multi-group")} resource-group " +
                    "locator; a resource type registers exactly one kind of locator.");
            return existing;
        }

        /// <summary>
        ///     Registers how the Mediator finds the additional targets of a <typeparamref name="TOperation" /> that
        ///     only stored data identifies. Register it with the feature's permission set.
        /// </summary>
        public IServiceCollection AddStoredResourceTargets<TOperation, TResolver>()
            where TOperation : ITenantStoredTargetsOperation
            where TResolver : class, IStoredResourceTargets<TOperation>
        {
            services.TryAddScoped<IStoredResourceTargets<TOperation>, TResolver>();
            if (!services.Any(descriptor => descriptor.ServiceType == typeof(StoredResourceTargetsRegistration) &&
                    descriptor.ImplementationInstance is StoredResourceTargetsRegistration { } existing &&
                    existing.OperationType == typeof(TOperation)))
                services.AddSingleton(
                    new StoredResourceTargetsRegistration(
                        typeof(TOperation),
                        static (
                            provider, operation,
                            cancellationToken) => provider.GetRequiredService<IStoredResourceTargets<TOperation>>()
                            .ResolveAsync((TOperation)operation, cancellationToken)));
            return services.AddTenantPermissionCatalog();
        }

        public IServiceCollection AddTenantPermissionCatalog()
        {
            services.TryAddSingleton(provider =>
                new TenantPermissionCatalog(provider.GetServices<TenantPermissionSet>()));
            services.TryAddSingleton<IResourceGroupAccessResolver, MembershipResourceGroupAccessResolver>();
            services.TryAddSingleton(provider => new ResourceGroupLocators(
                provider.GetServices<ResourceGroupLocatorRegistration>(),
                provider.GetServices<StoredResourceTargetsRegistration>()));
            services.TryAddScoped<ResourceGroupAuthorizer>();
            services.TryAddScoped<AuthorizedNames>();
            services.TryAddScoped<ITenantPermissionEvaluator, TenantPermissionEvaluator>();
            services.TryAddSingleton<TenantPermissionEvaluatorFactory>();
            if (services.All(descriptor => descriptor.ImplementationType != typeof(TenantPermissionStartupValidation)))
                services.AddHostedService<TenantPermissionStartupValidation>();
            return services;
        }
    }
}

/// <summary>
///     Prevents startup with an invalid catalog, a named resource type whose permissions are not resource-group
///     scoped, or an endpoint whose operation is unclassified or requires an undeclared permission. Building the endpoints runs their declaration conventions.
/// </summary>
public sealed class TenantPermissionStartupValidation(
    IServiceProvider services
) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var catalog = services.GetRequiredService<TenantPermissionCatalog>();
        var errors = services.GetRequiredService<ResourceGroupLocators>().Validate(catalog);
        if (errors.Count > 0)
            throw new InvalidOperationException(
                "The resource-group locators are invalid:" + Environment.NewLine +
                string.Join(Environment.NewLine, errors));
        _ = services.GetService<EndpointDataSource>()?.Endpoints;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
