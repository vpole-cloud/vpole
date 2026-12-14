// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.WebServices.Application;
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
    ///     Registers every feature permission set and each migrated feature's resource-group locator, as the
    ///     production feature registrations do.
    /// </summary>
    public static void AddTenantAuthorization(IServiceCollection services)
    {
        foreach (var permissions in PermissionSets)
            services.AddTenantPermissions(permissions);
        services.AddWebServicesAuthorization();
    }

    /// <summary>Every Mediator request type the feature Application assemblies define.</summary>
    public static IReadOnlyList<Type> MediatorRequests { get; } = ApplicationAssemblies
        .SelectMany(assembly => assembly.GetTypes())
        .Where(type => type is { IsAbstract: false, IsInterface: false } && type.GetInterfaces()
            .Any(candidate => candidate.IsGenericType &&
                candidate.GetGenericTypeDefinition() == typeof(Pole.Mediator.IMediatorRequest<>)))
        .ToArray();

    private static IReadOnlyList<Assembly> LoadApplicationAssemblies()
    {
        var loaded = new Dictionary<string, Assembly>(StringComparer.Ordinal);
        var pending = new Queue<Assembly>([typeof(MapApi).Assembly]);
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
