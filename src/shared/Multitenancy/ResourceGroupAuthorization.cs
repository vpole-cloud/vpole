// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Reflection;
using Pole.Multitenancy.Primitives;

namespace Pole.Features.Core.Multitenancy;

// An operation whose permission is resource-group scoped declares exactly one of the targets below. The
// Mediator authorizes it in the target's group; the handler loads by tenant and ID and never repeats the check.

/// <summary>
///     Acts on one existing group-owned resource: the operation is authorized in the group of the resource with
///     <see cref="ResourceId" />. A nested route (a deployment, hostname, token or release) targets its parent.
///     A resource outside the caller's read scope is reported as not found.
/// </summary>
public interface ITenantResourceOperation<TResource> : ITenantOperation
    where TResource : IResourceGroupOwned
{
    string ResourceId { get; }
}

/// <summary>
///     The common shape of <see cref="ITenantResourceOperation{TResource}" />: the request's <see cref="Id" /> is the
///     ID of the targeted resource. In a nested route (<c>/{Id}/deployments/{DeploymentId}</c>) it is the parent's ID.
///     A request whose resource ID has another name implements <see cref="ITenantResourceOperation{TResource}" />.
/// </summary>
public interface ITenantResourceByIdOperation<TResource> : ITenantResourceOperation<TResource>
    where TResource : IResourceGroupOwned
{
    string Id { get; }

    string ITenantResourceOperation<TResource>.ResourceId => Id;
}

/// <summary>Creates a resource in a group: the operation is authorized in <see cref="ResourceGroupId" />.</summary>
public interface ITenantResourceGroupTarget : ITenantOperation
{
    string ResourceGroupId { get; }
}

/// <summary>
///     Lists group-owned resources. The handler filters with
///     <see cref="ITenantPermissionEvaluator.ReadScopeFor(ITenantReadScopedOperation)" />: only the readable groups
///     whose role grants the declared permission. The Mediator rejects the operation when that scope is empty.
/// </summary>
public interface ITenantReadScopedOperation : ITenantOperation;

public enum ResourceGroupDeclarationKind
{
    Resource,
    ResourceGroup,
    ReadScopedList,
}

/// <summary>One resource-group target an operation declares; <see cref="ResourceType" /> only for a resource.</summary>
public sealed record ResourceGroupDeclaration(
    ResourceGroupDeclarationKind Kind,
    Type? ResourceType = null
);

public static class ResourceGroupDeclarations
{
    private static readonly ConcurrentDictionary<Type, IReadOnlyList<ResourceGroupDeclaration>> Cache = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo> ResourceIds = new();

    /// <summary>The ID an operation declares for its <paramref name="resourceType" /> target.</summary>
    public static string ResourceIdOf(object operation, Type resourceType) => (string?)ResourceIds.GetOrAdd(
            resourceType,
            static type => typeof(ITenantResourceOperation<>).MakeGenericType(type)
                .GetProperty(nameof(ITenantResourceOperation<>.ResourceId))!)
        .GetValue(operation) ?? "";

    /// <summary>The resource-group targets an operation type declares; a valid operation declares at most one.</summary>
    public static IReadOnlyList<ResourceGroupDeclaration> Of(Type operationType) => Cache.GetOrAdd(
        operationType,
        static type =>
        {
            var declarations = type.GetInterfaces()
                .Where(candidate => candidate.IsGenericType &&
                    candidate.GetGenericTypeDefinition() == typeof(ITenantResourceOperation<>))
                .Select(candidate => new ResourceGroupDeclaration(
                    ResourceGroupDeclarationKind.Resource,
                    candidate.GetGenericArguments()[0]))
                .ToList();
            if (typeof(ITenantResourceGroupTarget).IsAssignableFrom(type))
                declarations.Add(new ResourceGroupDeclaration(ResourceGroupDeclarationKind.ResourceGroup));
            if (typeof(ITenantReadScopedOperation).IsAssignableFrom(type))
                declarations.Add(new ResourceGroupDeclaration(ResourceGroupDeclarationKind.ReadScopedList));
            return declarations.AsReadOnly();
        });
}

/// <summary>Finds the group of a resource the caller can see. One small lookup: read scope, ID, group only.</summary>
public interface IResourceGroupLocator<TResource>
    where TResource : IResourceGroupOwned
{
    /// <summary>The resource's group, or null when it does not exist in the scope's tenant or lies outside it.</summary>
    Task<string?> LocateAsync(TenantReadScope scope, string resourceId, CancellationToken cancellationToken);
}

/// <summary>
///     The feature's own 404 for a missing or hidden resource, such as <c>web-services.not-found</c> with the
///     resource ID in the <paramref name="ResourceIdName" /> extension.
/// </summary>
public sealed record ResourceNotFoundProblem(
    string Code,
    string Title,
    string ResourceIdName
);

/// <summary>A feature's locator for one resource type, registered with its permission set.</summary>
public sealed record ResourceGroupLocatorRegistration(
    Type ResourceType,
    ResourceNotFoundProblem NotFound,
    Func<IServiceProvider, TenantReadScope, string, CancellationToken, Task<string?>> Locate
);

/// <summary>The registered locators by resource type. Startup rejects a declared resource without one.</summary>
public sealed class ResourceGroupLocators
{
    private readonly FrozenDictionary<Type, ResourceGroupLocatorRegistration> registrations;

    public ResourceGroupLocators(IEnumerable<ResourceGroupLocatorRegistration> registrations)
    {
        var byType = new Dictionary<Type, ResourceGroupLocatorRegistration>();
        foreach (var registration in registrations)
            if (!byType.TryAdd(registration.ResourceType, registration) &&
                !ReferenceEquals(byType[registration.ResourceType], registration))
                throw new InvalidOperationException(
                    $"Resource type '{registration.ResourceType.FullName}' has more than one resource-group locator.");
        this.registrations = byType.ToFrozenDictionary();
    }

    public bool Contains(Type resourceType) => registrations.ContainsKey(resourceType);

    public ResourceGroupLocatorRegistration? Find(Type resourceType) =>
        registrations.GetValueOrDefault(resourceType);
}

/// <summary>The caller may act: <see cref="ResourceGroupId" /> is the group that granted the permission.</summary>
public sealed record ResourceGroupAccessGranted(
    string ResourceGroupId
);

/// <summary>The resource does not exist in the active tenant or is outside the caller's read scope.</summary>
public sealed record ResourceGroupResourceNotFound(
    string ResourceId,
    ResourceNotFoundProblem Problem
);

/// <summary>The caller's role in the target group does not grant the permission.</summary>
public sealed record ResourceGroupPermissionRequired(
    string Permission
);

public union ResourceGroupAccess(
    ResourceGroupAccessGranted,
    ResourceGroupResourceNotFound,
    ResourceGroupPermissionRequired);

/// <summary>
///     The resource-group checks the Mediator applies to declared operations. A credential operation, which the
///     pipeline does not authorize, uses the same check for its signed-in caller.
/// </summary>
public sealed class ResourceGroupAuthorizer(
    ITenantPermissionEvaluator permissions,
    ResourceGroupLocators locators,
    IServiceProvider services
)
{
    public Task<ResourceGroupAccess> AuthorizeResourceAsync<TResource>(
        string resourceId,
        string permission,
        CancellationToken cancellationToken)
        where TResource : IResourceGroupOwned =>
        AuthorizeResourceAsync(typeof(TResource), resourceId, permission, cancellationToken);

    public async Task<ResourceGroupAccess> AuthorizeResourceAsync(
        Type resourceType,
        string resourceId,
        string permission,
        CancellationToken cancellationToken)
    {
        var locator = locators.Find(resourceType) ?? throw new InvalidOperationException(
            $"Resource type '{resourceType.FullName}' has no registered resource-group locator.");
        var group = string.IsNullOrWhiteSpace(resourceId)
            ? null
            : await locator.Locate(services, permissions.ReadScope, resourceId, cancellationToken);
        if (group is null)
            return new ResourceGroupResourceNotFound(resourceId, locator.NotFound);
        return permissions.Has(permission, group)
            ? new ResourceGroupAccessGranted(group)
            : new ResourceGroupPermissionRequired(permission);
    }

    public ResourceGroupAccess AuthorizeResourceGroup(string resourceGroupId, string permission) =>
        permissions.Has(permission, resourceGroupId)
            ? new ResourceGroupAccessGranted(resourceGroupId)
            : new ResourceGroupPermissionRequired(permission);

    public bool AuthorizeReadScopedList(string permission) => !permissions.ReadScopeFor(permission).IsEmpty;
}
