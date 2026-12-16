// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Platform.Hosting;
using Pole.Server.Extensions;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>The feature Application assemblies the production server references, and what they declare.</summary>
public static class ProductionFeatures
{
    public static IReadOnlyList<Assembly> ApplicationAssemblies { get; } = LoadApplicationAssemblies();

    /// <summary>Every <c>*Permissions.Set</c> a feature declares, in C# or as an F# module value.</summary>
    public static IReadOnlyList<TenantPermissionSet> PermissionSets { get; } = ApplicationAssemblies
        .SelectMany(assembly => assembly.GetTypes())
        .Where(type => type is { IsAbstract: true, IsSealed: true } &&
            type.Name.EndsWith("Permissions", StringComparison.Ordinal))
        .Select(type => type.GetProperty("Set", BindingFlags.Public | BindingFlags.Static)?.GetValue(null))
        .OfType<TenantPermissionSet>()
        .ToArray();

    /// <summary>
    ///     The production composition (<c>AddPolePlatform</c> plus <c>AddServiceFeatures</c>) as registrations only;
    ///     nothing is resolved, so no infrastructure is needed.
    /// </summary>
    public static IReadOnlyList<ServiceDescriptor> ProductionRegistrations { get; } = ComposeProductionRegistrations();

    /// <summary>The resource-group locators the production composition registers.</summary>
    public static IReadOnlyList<ResourceGroupLocatorRegistration> LocatorRegistrations { get; } =
        ProductionRegistrations
            .Where(descriptor => descriptor.ServiceType == typeof(ResourceGroupLocatorRegistration))
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<ResourceGroupLocatorRegistration>()
            .ToArray();

    /// <summary>The stored-target resolvers the production composition registers.</summary>
    public static IReadOnlyList<StoredResourceTargetsRegistration> StoredTargetRegistrations { get; } =
        ProductionRegistrations
            .Where(descriptor => descriptor.ServiceType == typeof(StoredResourceTargetsRegistration))
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<StoredResourceTargetsRegistration>()
            .ToArray();

    /// <summary>The production locators and stored-target resolvers, as the Mediator sees them.</summary>
    public static ResourceGroupLocators Locators { get; } = new(LocatorRegistrations, StoredTargetRegistrations);

    /// <summary>
    ///     Registers every feature permission set and the production resource-group locators, for hosts that map
    ///     the production endpoint graph without composing every feature.
    /// </summary>
    public static void AddTenantAuthorization(IServiceCollection services)
    {
        foreach (var permissions in PermissionSets)
            services.AddTenantPermissions(permissions);
        foreach (var descriptor in ProductionRegistrations.Where(descriptor =>
                     descriptor.ServiceType == typeof(ResourceGroupLocatorRegistration) ||
                     descriptor.ServiceType == typeof(StoredResourceTargetsRegistration) ||
                     descriptor.ServiceType.IsGenericType &&
                     (descriptor.ServiceType.GetGenericTypeDefinition() == typeof(IResourceGroupLocator<>) ||
                         descriptor.ServiceType.GetGenericTypeDefinition() == typeof(IStoredResourceTargets<>))))
            services.Add(descriptor);
    }

    /// <summary>Every Mediator request type the feature Application assemblies define.</summary>
    public static IReadOnlyList<Type> MediatorRequests { get; } = ApplicationAssemblies
        .SelectMany(assembly => assembly.GetTypes())
        .Where(type => type is { IsAbstract: false, IsInterface: false } && type.GetInterfaces()
            .Any(candidate => candidate.IsGenericType &&
                candidate.GetGenericTypeDefinition() == typeof(Pole.Mediator.IMediatorRequest<>)))
        .ToArray();

    private static IReadOnlyList<ServiceDescriptor> ComposeProductionRegistrations()
    {
        var configuration = new ConfigurationBuilder().Build();
        return new ServiceCollection()
            .AddPolePlatform(configuration, [], [], [])
            .AddServiceFeatures(configuration)
            .ToArray();
    }

    private static IReadOnlyList<Assembly> LoadApplicationAssemblies()
    {
        var loaded = new Dictionary<string, Assembly>(StringComparer.Ordinal);
        var pending = new Queue<Assembly>([typeof(Pole.Server.Extensions.MapApi).Assembly]);
        while (pending.TryDequeue(out var assembly))
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                if (reference.Name is not { } name || !name.StartsWith("Pole.", StringComparison.Ordinal) ||
                    loaded.ContainsKey(name))
                    continue;
                var next = Assembly.Load(reference);
                loaded.Add(name, next);
                pending.Enqueue(next);
            }

        return loaded.Values
            .Where(assembly => assembly.GetName().Name is { } name &&
                name.StartsWith("Pole.Features.", StringComparison.Ordinal) &&
                name.EndsWith(".Application", StringComparison.Ordinal))
            .OrderBy(assembly => assembly.GetName().Name, StringComparer.Ordinal)
            .ToArray();
    }
}
