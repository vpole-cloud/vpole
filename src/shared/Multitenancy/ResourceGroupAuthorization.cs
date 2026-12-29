// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Reflection;
using System.Text.Json.Serialization;
using Pole.Actors;
using Pole.Multitenancy.Primitives;

namespace Pole.Features.Core.Multitenancy;

// An operation whose permission is resource-group scoped declares exactly one of the primary targets below, and
// optionally additional targets for the other resources it changes or reads. The Mediator authorizes every target
// in its own group before the handler runs; the handler loads by tenant and ID and never repeats the check.

/// <summary>
///     Acts on one existing group-owned resource: the operation is authorized in the group of the resource with
///     <see cref="ResourceId" />. A nested route (a deployment, hostname, token or release) targets its parent.
///     A resource outside the caller's read scope is reported as not found. A resource group itself is a
///     <typeparamref name="TResource" /> whose locator answers with its own ID.
/// </summary>
public interface ITenantResourceOperation<TResource> : ITenantOperation
    where TResource : ITenantOwned
{
    string ResourceId { get; }
}

/// <summary>
///     The common shape of <see cref="ITenantResourceOperation{TResource}" />: the request's <see cref="Id" /> is the
///     ID of the targeted resource. In a nested route (<c>/{Id}/bindings/{BindingId}</c>) it is the parent's ID.
///     A request whose resource ID has another name implements <see cref="ITenantResourceOperation{TResource}" />.
/// </summary>
public interface ITenantResourceByIdOperation<TResource> : ITenantResourceOperation<TResource>
    where TResource : ITenantOwned
{
    string Id { get; }

    string ITenantResourceOperation<TResource>.ResourceId => Id;
}

/// <summary>
///     Acts on one existing resource whose type the request names at runtime, such as the one of a telemetry binding:
///     the operation is authorized in that resource's group. The type resolves through the locators registered with a
///     <see cref="NamedResourceType" />. When the request chose the type, a name no feature registered is a 400
///     validation problem keyed by <see cref="ResourceTypeField" />; when the server fixes it, an unregistered name is
///     a server error. A missing resource, or one outside the caller's read scope, is reported with the named type's
///     own 404.
/// </summary>
public interface ITenantNamedResourceOperation : ITenantOperation
{
    /// <summary>The stable resource type name, such as <c>pole/postgresql</c>.</summary>
    string ResourceType { get; }

    string ResourceId { get; }

    /// <summary>
    ///     The request field that names the type, for the 400 an unknown name produces; <see langword="null" /> when the
    ///     server fixes the type, such as a feature that names another feature's type it cannot reference.
    /// </summary>
    string? ResourceTypeField { get; }
}

/// <summary>
///     A resource as a request or a manifest names it: its manifest kind, such as <c>WebService</c>, and its
///     tenant-unique name.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResourceReference(
    string Kind,
    string Name
);

/// <summary>
///     Acts on, or creates something for, one existing resource whose kind and name the request gives, such as the
///     source of a new connection: the operation is authorized in that resource's group. The kind resolves through
///     <see cref="NamedResourceType.Kind" />; one that no feature can find by name is a 400 validation problem keyed by
///     <see cref="PrimaryResourceKindField" />. A missing resource and a hidden one get the same 404 of the owning
///     feature. The handler reads the authorized type and ID from <see cref="AuthorizedNames.ResourceOf" />.
/// </summary>
public interface ITenantResourceByKindOperation : ITenantOperation
{
    ResourceReference PrimaryResource { get; }

    /// <summary>The request field that gives the kind, such as <c>source.kind</c>.</summary>
    string PrimaryResourceKindField { get; }
}

/// <summary>Creates a resource in a group: the operation is authorized in <see cref="ResourceGroupId" />.</summary>
public interface ITenantResourceGroupTarget : ITenantOperation
{
    string ResourceGroupId { get; }
}

/// <summary>
///     An operation on an existing resource that the request names. Declare it through
///     <see cref="ITenantResourceByNameOperation{TResource}" />.
/// </summary>
public interface ITenantResourceByNameOperation : ITenantOperation
{
    string ResourceName { get; }
}

/// <summary>
///     Authorized like <see cref="ITenantResourceOperation{TResource}" />, but by name. The handler reads the resource ID
///     that was authorized from <see cref="AuthorizedNames" /> and must refuse any other resource with that name.
/// </summary>
public interface ITenantResourceByNameOperation<TResource> : ITenantResourceByNameOperation
    where TResource : ITenantOwned;

/// <summary>
///     A creation in a group that the request names. A missing group and one outside the read scope get the same 404.
///     The handler reads the authorized group ID from <see cref="AuthorizedNames" />.
/// </summary>
public interface ITenantResourceGroupByNameTarget : ITenantOperation
{
    string ResourceGroupName { get; }
}

/// <summary>
///     Lists group-owned resources. The handler filters with
///     <see cref="ITenantPermissionEvaluator.ReadScopeFor(ITenantReadScopedOperation)" />: only the readable groups
///     whose role grants the declared permission. The Mediator rejects the operation when that scope is empty.
/// </summary>
public interface ITenantReadScopedOperation : ITenantOperation;

/// <summary>
///     Creates a resource group, or another object that no existing group contains: the declared permission must be
///     granted in every group of the tenant, which only a tenant-wide role does. A caller whose access covers selected
///     groups is rejected, even when one of them grants the permission.
/// </summary>
public interface ITenantAllResourceGroupsOperation : ITenantOperation;

/// <summary>
///     Changes or reads other resources besides its primary target, such as the consumer a Secret is bound to. The
///     Mediator checks each target after the primary one, with the permission the target names: a missing or hidden
///     target is reported with its own feature's 404, a missing permission with 403. The targets are named by the
///     request itself; a target that only stored data identifies is resolved by
///     <see cref="IStoredResourceTargets{TOperation}" />.
/// </summary>
public interface ITenantMultiResourceOperation : ITenantOperation
{
    IEnumerable<ResourceTarget> AdditionalTargets { get; }
}

/// <summary>
///     Like <see cref="ITenantMultiResourceOperation" />, for targets that only stored data identifies, such as the
///     consumer of an existing secret binding. The feature registers an <see cref="IStoredResourceTargets{TOperation}" />
///     with <c>AddStoredResourceTargets</c>; the Mediator resolves the targets after the primary target passed.
/// </summary>
public interface ITenantStoredTargetsOperation : ITenantOperation;

/// <summary>
///     Resolves the additional targets of an <see cref="ITenantStoredTargetsOperation" /> from stored data. It runs
///     only after the primary target passed, so it may load that resource by tenant and ID. An empty result means
///     that no other resource is involved (for example, an unknown binding, which the handler then reports).
/// </summary>
public interface IStoredResourceTargets<in TOperation>
    where TOperation : ITenantStoredTargetsOperation
{
    Task<IReadOnlyList<ResourceTarget>> ResolveAsync(TOperation operation, CancellationToken cancellationToken);
}

/// <summary>The access an additional target needs on a resource type named at runtime.</summary>
public enum ResourceAccess
{
    Read,
    Write,
}

/// <summary>
///     One additional resource an operation involves: its type, its ID and the permission it needs there. The type is
///     either a CLR type with a registered locator or a stable name registered with <see cref="NamedResourceType" />,
///     for a type the request chooses (a secret consumer). A named target either states its permission or asks for
///     <see cref="ResourceAccess" />, which the named type maps to its own permission. <see cref="Field" /> names the
///     request field that chose a named type, for the 400 an unknown name produces. A named type the server chooses (a
///     constant of another feature's contracts, or a stored value) has no field: an unregistered one is a server error.
///     A command that names its resources gives <see cref="ResourceName" /> instead of the ID, and
///     <see cref="ResourceKind" /> instead of the type when the request chooses that too.
/// </summary>
public sealed record ResourceTarget
{
    private ResourceTarget(
        Type? resourceType,
        string? resourceTypeName,
        string resourceId,
        string? permission,
        ResourceAccess? access,
        string? field)
    {
        ResourceType = resourceType;
        ResourceTypeName = resourceTypeName;
        ResourceId = resourceId ?? "";
        Permission = permission;
        Access = access;
        Field = field;
    }

    public Type? ResourceType { get; }

    public string? ResourceTypeName { get; }

    public string ResourceId { get; }

    /// <summary>The name to look the resource up by, or null when <see cref="ResourceId" /> identifies it.</summary>
    public string? ResourceName { get; private init; }

    /// <summary>The manifest kind the request gives, or null when the type is given directly.</summary>
    public string? ResourceKind { get; private init; }

    public string? Permission { get; }

    public ResourceAccess? Access { get; }

    public string? Field { get; }

    /// <summary>A resource of a known type that needs <paramref name="permission" /> in its group.</summary>
    public static ResourceTarget Of<TResource>(string resourceId, string permission)
        where TResource : ITenantOwned
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        return new ResourceTarget(typeof(TResource), null, resourceId, permission, null, null);
    }

    /// <summary>A resource whose type the request names, needing the type's own permission for <paramref name="access" />.</summary>
    public static ResourceTarget Named(
        string resourceTypeName,
        string resourceId,
        ResourceAccess access,
        string field)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        return new ResourceTarget(null, resourceTypeName ?? "", resourceId, null, access, field);
    }

    /// <summary>A resource whose type the request names, needing <paramref name="permission" /> in its group.</summary>
    public static ResourceTarget Named(
        string resourceTypeName,
        string resourceId,
        string permission,
        string field)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        return new ResourceTarget(null, resourceTypeName ?? "", resourceId, permission, null, field);
    }

    /// <summary>
    ///     A resource of a named type the server chooses, such as another feature's type from its contracts or the
    ///     stored type of a binding's consumer, needing the type's own permission for <paramref name="access" />.
    /// </summary>
    public static ResourceTarget KnownNamed(
        string resourceTypeName,
        string resourceId,
        ResourceAccess access)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceTypeName);
        return new ResourceTarget(null, resourceTypeName, resourceId, null, access, null);
    }

    /// <summary>A resource of a named type the server chooses, needing <paramref name="permission" /> in its group.</summary>
    public static ResourceTarget KnownNamed(
        string resourceTypeName,
        string resourceId,
        string permission)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceTypeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        return new ResourceTarget(null, resourceTypeName, resourceId, permission, null, null);
    }

    /// <summary>
    ///     A resource of a type the server chooses, which the request names. The handler reads the ID that was authorized
    ///     from <see cref="AuthorizedNames.TargetIdOf" /> and must refuse any other resource with that name.
    /// </summary>
    public static ResourceTarget KnownByName(
        string resourceTypeName,
        string resourceName,
        ResourceAccess access)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceTypeName);
        return new ResourceTarget(null, resourceTypeName, "", null, access, null) { ResourceName = resourceName ?? "" };
    }

    /// <summary>
    ///     A resource whose kind and name the request gives, needing the type's own permission for
    ///     <paramref name="access" />. The handler reads the type and ID that were authorized from
    ///     <see cref="AuthorizedNames.TargetOf" />. <paramref name="kindField" /> is the request field of the kind.
    /// </summary>
    public static ResourceTarget ByKind(
        ResourceReference resource,
        ResourceAccess access,
        string kindField) => ByKind(resource, null, access, kindField);

    /// <summary>A resource whose kind and name the request gives, needing <paramref name="permission" /> in its group.</summary>
    public static ResourceTarget ByKind(
        ResourceReference resource,
        string permission,
        string kindField)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        return ByKind(resource, permission, null, kindField);
    }

    private static ResourceTarget ByKind(
        ResourceReference resource,
        string? permission,
        ResourceAccess? access,
        string kindField)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentException.ThrowIfNullOrWhiteSpace(kindField);
        return new ResourceTarget(null, null, "", permission, access, kindField)
        {
            ResourceKind = resource.Kind ?? "",
            ResourceName = resource.Name ?? "",
        };
    }
}

/// <summary>
///     The stable name under which a feature registers a resource type for targets named at runtime, such as a secret
///     consumer's resource type ID, and its permissions for each <see cref="ResourceAccess" />. <see cref="Kind" /> is
///     the type's kind in a manifest, for requests that give a resource by kind and name.
/// </summary>
public sealed record NamedResourceType(
    string Name,
    string ReadPermission,
    string WritePermission,
    string? Kind = null
)
{
    public string PermissionFor(ResourceAccess access) => access switch
    {
        ResourceAccess.Read => ReadPermission,
        ResourceAccess.Write => WritePermission,
        _ => throw new ArgumentOutOfRangeException(nameof(access), access, "Unknown resource access."),
    };
}

/// <summary>The operation types whose stored additional targets a feature resolves.</summary>
public sealed record StoredResourceTargetsRegistration(
    Type OperationType,
    Func<IServiceProvider, object, CancellationToken, Task<IReadOnlyList<ResourceTarget>>> Resolve
);

public enum ResourceGroupDeclarationKind
{
    Resource,
    ResourceByName,
    NamedResource,
    ResourceByKind,
    ResourceGroup,
    ResourceGroupByName,
    ReadScopedList,
    AllResourceGroups,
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

    /// <summary>Whether an operation type declares additional targets, named by the request or resolved from storage.</summary>
    public static bool DeclaresAdditionalTargets(Type operationType) =>
        typeof(ITenantMultiResourceOperation).IsAssignableFrom(operationType) ||
        typeof(ITenantStoredTargetsOperation).IsAssignableFrom(operationType);

    /// <summary>The primary resource-group targets an operation type declares; a valid operation declares at most one.</summary>
    public static IReadOnlyList<ResourceGroupDeclaration> Of(Type operationType) => Cache.GetOrAdd(
        operationType,
        static type =>
        {
            var declarations = Targets(typeof(ITenantResourceOperation<>), ResourceGroupDeclarationKind.Resource)
                .Concat(Targets(typeof(ITenantResourceByNameOperation<>), ResourceGroupDeclarationKind.ResourceByName))
                .ToList();
            if (typeof(ITenantNamedResourceOperation).IsAssignableFrom(type))
                declarations.Add(new ResourceGroupDeclaration(ResourceGroupDeclarationKind.NamedResource));
            if (typeof(ITenantResourceByKindOperation).IsAssignableFrom(type))
                declarations.Add(new ResourceGroupDeclaration(ResourceGroupDeclarationKind.ResourceByKind));
            if (typeof(ITenantResourceGroupTarget).IsAssignableFrom(type))
                declarations.Add(new ResourceGroupDeclaration(ResourceGroupDeclarationKind.ResourceGroup));
            if (typeof(ITenantResourceGroupByNameTarget).IsAssignableFrom(type))
                declarations.Add(new ResourceGroupDeclaration(ResourceGroupDeclarationKind.ResourceGroupByName));
            if (typeof(ITenantReadScopedOperation).IsAssignableFrom(type))
                declarations.Add(new ResourceGroupDeclaration(ResourceGroupDeclarationKind.ReadScopedList));
            if (typeof(ITenantAllResourceGroupsOperation).IsAssignableFrom(type))
                declarations.Add(new ResourceGroupDeclaration(ResourceGroupDeclarationKind.AllResourceGroups));
            return declarations.AsReadOnly();

            IEnumerable<ResourceGroupDeclaration> Targets(Type marker, ResourceGroupDeclarationKind kind) => type
                .GetInterfaces()
                .Where(candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == marker)
                .Select(candidate => new ResourceGroupDeclaration(kind, candidate.GetGenericArguments()[0]));
        });
}

/// <summary>
///     Finds the group of a resource the caller can see. One small lookup: read scope, ID, group only. Locate by tenant
///     and ID only and never filter by lifecycle (deleting, soft-deleted): a stale Secret detach treats "not located
///     under all groups" as "deleted" and falls back to the Secret's own permission.
/// </summary>
public interface IResourceGroupLocator<TResource>
    where TResource : ITenantOwned
{
    /// <summary>The resource's group, or null when it does not exist in the scope's tenant or lies outside it.</summary>
    Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken);
}

/// <summary>A resource found by name, with its group.</summary>
public sealed record LocatedResource(
    string ResourceId,
    string ResourceGroupId
);

/// <summary>A locator that also finds the resource by its tenant-unique name.</summary>
public interface IResourceNameLocator<TResource> : IResourceGroupLocator<TResource>
    where TResource : ITenantOwned
{
    /// <summary>The resource, or null when the name does not exist in the scope's tenant or lies outside the scope.</summary>
    Task<LocatedResource?> LocateByNameAsync(
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken);
}

/// <summary>The resource that authorization found behind a kind and a name: its stable type name and its ID.</summary>
public sealed record AuthorizedResource(
    string ResourceTypeName,
    string ResourceId
);

/// <summary>
///     The IDs behind the names that authorization accepted in this scope. A name can move to another resource, possibly
///     in another group, before the handler writes, so the handler compares what it loads with the authorized ID.
/// </summary>
public sealed class AuthorizedNames
{
    private readonly Dictionary<ITenantOperation, string> ids = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<ITenantOperation, AuthorizedResource> resources = new(
        ReferenceEqualityComparer.Instance);

    private readonly Dictionary<ITenantOperation, Dictionary<NamedTargetKey, AuthorizedResource>> targets = new(
        ReferenceEqualityComparer.Instance);

    /// <summary>
    ///     The resource ID, or for a creation the group ID, that <paramref name="actor" /> was authorized for with this
    ///     operation instance. Null only for an automation actor, whose authority covers the name itself.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     Another actor sent an instance that the pipeline did not authorize by name, such as a copy of the command.
    /// </exception>
    public string? IdOf(ITenantOperation operation, Actor actor) =>
        ids.TryGetValue(operation, out var id) ? id : Unauthorized<string>(operation, actor);

    /// <summary>
    ///     The primary resource of <paramref name="operation" /> that <paramref name="actor" /> was authorized for with
    ///     this operation instance. Null only for an automation actor: as with <see cref="TargetOf" />, the handler takes
    ///     the type and ID that the actor's accepted plan contains and never looks the name up.
    /// </summary>
    /// <exception cref="InvalidOperationException">The same as for <see cref="IdOf" />.</exception>
    public AuthorizedResource? ResourceOf(ITenantResourceByKindOperation operation, Actor actor) =>
        resources.TryGetValue(operation, out var resource)
            ? resource
            : Unauthorized<AuthorizedResource>(operation, actor);

    /// <summary>
    ///     The ID of the additional target <paramref name="target" />, given by <see cref="ResourceTarget.KnownByName" />,
    ///     that <paramref name="actor" /> was authorized for with this operation instance and this access. Null only for
    ///     an automation actor. Its authority covers the resource of the command, not this one, so the handler takes the
    ///     ID that the actor's accepted plan contains and never looks the name up.
    /// </summary>
    /// <exception cref="InvalidOperationException">The same as for <see cref="IdOf" />, or another access.</exception>
    public string? TargetIdOf(
        ITenantOperation operation,
        ResourceTarget target,
        Actor actor) => TargetOf(operation, target, actor)?.ResourceId;

    /// <summary>
    ///     Like <see cref="TargetIdOf" />, with the type: the handler of a target given by kind and name learns both from
    ///     authorization. The target must state the same kind or type, name, and access or permission.
    /// </summary>
    /// <exception cref="InvalidOperationException">The same as for <see cref="TargetIdOf" />.</exception>
    public AuthorizedResource? TargetOf(
        ITenantOperation operation,
        ResourceTarget target,
        Actor actor)
    {
        var key = KeyOf(target);
        return targets.TryGetValue(operation, out var authorized) && authorized.TryGetValue(key, out var resource)
            ? resource
            : Unauthorized<AuthorizedResource>(operation, actor);
    }

    internal void Record(ITenantOperation operation, string id) => ids[operation] = id;

    internal void Record(ITenantResourceByKindOperation operation, AuthorizedResource resource) =>
        resources[operation] = resource;

    internal void RecordTarget(
        ITenantOperation operation,
        ResourceTarget target,
        AuthorizedResource resource)
    {
        if (!targets.TryGetValue(operation, out var authorized))
            targets[operation] = authorized = [];
        authorized[KeyOf(target)] = resource;
    }

    private static NamedTargetKey KeyOf(ResourceTarget target) => target.ResourceName is { } name
        ? new NamedTargetKey(target.ResourceTypeName, target.ResourceKind, name, target.Access, target.Permission)
        : throw new ArgumentException("The target is not given by name.", nameof(target));

    private static T? Unauthorized<T>(ITenantOperation operation, Actor actor)
        where T : class => actor is AutomationActor
        ? null
        : throw new InvalidOperationException(
            $"Operation '{operation.GetType().FullName}' was not authorized by name in this scope.");

    private readonly record struct NamedTargetKey(
        string? Type,
        string? Kind,
        string Name,
        ResourceAccess? Access,
        string? Permission
    );
}

/// <summary>
///     Finds the groups of a resource that belongs to several groups at once, such as a connection from a resource in
///     one group to a resource in another. The resource is visible only when every one of its groups lies in the read
///     scope, and an operation on it needs its permission in every group. Like <see cref="IResourceGroupLocator{TResource}" />,
///     locate by tenant and ID only and never filter by lifecycle.
/// </summary>
public interface IMultiGroupResourceLocator<TResource>
    where TResource : ITenantOwned
{
    /// <summary>
    ///     The resource's groups, primary first, or null when it does not exist in the scope's tenant or any of its groups
    ///     lies outside the scope.
    /// </summary>
    Task<IReadOnlyList<string>?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken);
}

/// <summary>A resource of several groups found by name, with every one of its groups, primary first.</summary>
public sealed record LocatedMultiGroupResource(
    string ResourceId,
    IReadOnlyList<string> ResourceGroupIds
);

/// <summary>A locator that also finds a resource of several groups by its tenant-unique name.</summary>
public interface IMultiGroupResourceNameLocator<TResource> : IMultiGroupResourceLocator<TResource>
    where TResource : ITenantOwned
{
    /// <summary>
    ///     The resource, or null when the name does not exist in the scope's tenant or any of the resource's groups lies
    ///     outside the scope.
    /// </summary>
    Task<LocatedMultiGroupResource?> LocateByNameAsync(
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken);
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

/// <summary>
///     A feature's locator for one resource type, registered with its permission set. <see cref="Named" /> also
///     registers the type under a stable name, for targets whose type the request names. <see cref="LocateAll" /> is
///     set for a resource that belongs to several groups (<see cref="IMultiGroupResourceLocator{TResource}" />); then
///     <see cref="Locate" /> answers with its primary group, and authorization needs the permission in every group. A
///     lookup by name is <see cref="LocateByName" /> or, for a resource of several groups, <see cref="LocateAllByName" />.
/// </summary>
public sealed record ResourceGroupLocatorRegistration(
    Type ResourceType,
    ResourceNotFoundProblem NotFound,
    Func<IServiceProvider, TenantReadScope, string, CancellationToken, Task<string?>> Locate,
    NamedResourceType? Named = null,
    Func<IServiceProvider, TenantReadScope, string, CancellationToken, Task<IReadOnlyList<string>?>>? LocateAll = null,
    Func<IServiceProvider, TenantReadScope, string, CancellationToken, Task<LocatedResource?>>? LocateByName = null,
    bool IsResourceGroup = false,
    Func<IServiceProvider, TenantReadScope, string, CancellationToken, Task<LocatedMultiGroupResource?>>?
        LocateAllByName = null
)
{
    public bool FindsByName => LocateByName is not null || LocateAllByName is not null;

    /// <summary>The named resource with every one of its groups, or null when it is missing or any group is hidden.</summary>
    public async Task<LocatedMultiGroupResource?> LocateGroupsByNameAsync(
        IServiceProvider services,
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken)
    {
        if (LocateAllByName is not null)
            return await LocateAllByName(services, scope, name, cancellationToken) is
                { ResourceGroupIds.Count: > 0 } resource
                ? resource
                : null;
        var locate = LocateByName ?? throw new InvalidOperationException(
            $"Resource type '{ResourceType.FullName}' has no registered locator by name.");
        return await locate(services, scope, name, cancellationToken) is { } located
            ? new LocatedMultiGroupResource(located.ResourceId, [located.ResourceGroupId])
            : null;
    }

    /// <summary>Every group of the resource, primary first, or null when it is missing or any group is hidden.</summary>
    public async Task<IReadOnlyList<string>?> LocateGroupsAsync(
        IServiceProvider services,
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken)
    {
        if (LocateAll is not null)
            return await LocateAll(services, scope, resourceId, cancellationToken) is { Count: > 0 } groups
                ? groups
                : null;
        return await Locate(services, scope, resourceId, cancellationToken) is { } group ? [group] : null;
    }
}

/// <summary>
///     The registered locators by resource type and by stable name, and the stored-target resolvers by operation type.
///     Startup rejects a declared resource without a locator and a named type whose permissions are not
///     resource-group scoped.
/// </summary>
public sealed class ResourceGroupLocators
{
    private readonly FrozenDictionary<Type, ResourceGroupLocatorRegistration> registrations;
    private readonly FrozenDictionary<string, ResourceGroupLocatorRegistration> named;
    private readonly FrozenDictionary<string, ResourceGroupLocatorRegistration> kinds;
    private readonly FrozenDictionary<Type, StoredResourceTargetsRegistration> storedTargets;

    public ResourceGroupLocators(
        IEnumerable<ResourceGroupLocatorRegistration> registrations,
        IEnumerable<StoredResourceTargetsRegistration>? storedTargets = null)
    {
        var byType = new Dictionary<Type, ResourceGroupLocatorRegistration>();
        var byName = new Dictionary<string, ResourceGroupLocatorRegistration>(StringComparer.Ordinal);
        var byKind = new Dictionary<string, ResourceGroupLocatorRegistration>(StringComparer.Ordinal);
        foreach (var registration in registrations)
        {
            if (!byType.TryAdd(registration.ResourceType, registration) && !ReferenceEquals(
                    byType[registration.ResourceType],
                    registration))
                throw new InvalidOperationException(
                    $"Resource type '{registration.ResourceType.FullName}' has more than one resource-group locator.");
            if (registration.Named is { } name && (string.IsNullOrWhiteSpace(name.Name) ||
                    !byName.TryAdd(name.Name, registration) && !ReferenceEquals(byName[name.Name], registration)))
                throw new InvalidOperationException(
                    $"Resource type name '{name.Name}' is blank or registered for more than one resource type.");
            if (registration.Named?.Kind is { } kind && (string.IsNullOrWhiteSpace(kind) ||
                    !byKind.TryAdd(kind, registration) && !ReferenceEquals(byKind[kind], registration)))
                throw new InvalidOperationException(
                    $"Resource kind '{kind}' is blank or registered for more than one resource type.");
        }

        var resolvers = new Dictionary<Type, StoredResourceTargetsRegistration>();
        foreach (var resolver in storedTargets ?? [])
            if (!resolvers.TryAdd(resolver.OperationType, resolver) &&
                !ReferenceEquals(resolvers[resolver.OperationType], resolver))
                throw new InvalidOperationException(
                    $"Operation '{resolver.OperationType.FullName}' has more than one stored-target resolver.");

        this.registrations = byType.ToFrozenDictionary();
        ResourceGroup = byType.Values.SingleOrDefault(registration => registration.IsResourceGroup);
        named = byName.ToFrozenDictionary(StringComparer.Ordinal);
        kinds = byKind.ToFrozenDictionary(StringComparer.Ordinal);
        this.storedTargets = resolvers.ToFrozenDictionary();
    }

    public bool Contains(Type resourceType) => registrations.ContainsKey(resourceType);

    /// <summary>The registration that finds a resource group itself, or null when the host has none.</summary>
    public ResourceGroupLocatorRegistration? ResourceGroup { get; }

    public ResourceGroupLocatorRegistration? Find(Type resourceType) => registrations.GetValueOrDefault(resourceType);

    /// <summary>The registration of a resource type named at runtime, or null for an unknown name.</summary>
    public ResourceGroupLocatorRegistration? FindNamed(string resourceTypeName) =>
        named.GetValueOrDefault(resourceTypeName);

    /// <summary>The registration of a resource type by its manifest kind, or null for an unknown kind.</summary>
    public ResourceGroupLocatorRegistration? FindKind(string kind) => kinds.GetValueOrDefault(kind);

    public IReadOnlyCollection<NamedResourceType> NamedTypes =>
        named.Values.Select(registration => registration.Named!).ToArray();

    public bool ResolvesStoredTargets(Type operationType) => storedTargets.ContainsKey(operationType);

    public StoredResourceTargetsRegistration? FindStoredTargets(Type operationType) =>
        storedTargets.GetValueOrDefault(operationType);

    /// <summary>Why the named types are invalid for <paramref name="catalog" />: each permission must be resource-group scoped.</summary>
    public IReadOnlyList<string> Validate(TenantPermissionCatalog catalog) => named.Values
        .SelectMany(registration => new[] { registration.Named!.ReadPermission, registration.Named.WritePermission }
            .Where(permission => catalog.ScopeOf(permission) != TenantPermissionScope.ResourceGroup)
            .Select(permission =>
                $"Resource type name '{registration.Named!.Name}' maps to permission '{permission}', which is not a " +
                $"declared resource-group permission."))
        .ToArray();
}

/// <summary>
///     The caller may act: <see cref="ResourceGroupId" /> is the group that granted the permission, the primary group
///     of a resource that belongs to several groups.
/// </summary>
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

/// <summary>
///     A target names a resource type that no feature registered, or a kind that no locator finds by name; the request
///     field <see cref="Field" /> chose it.
/// </summary>
public sealed record ResourceGroupTargetTypeUnknown(
    string ResourceTypeName,
    string Field
);

public union ResourceGroupAccess(
    ResourceGroupAccessGranted,
    ResourceGroupResourceNotFound,
    ResourceGroupPermissionRequired);

/// <summary>The check of an additional target, which can also name an unknown resource type.</summary>
public union ResourceTargetAccess(
    ResourceGroupAccessGranted,
    ResourceGroupResourceNotFound,
    ResourceGroupPermissionRequired,
    ResourceGroupTargetTypeUnknown);

/// <summary>
///     The resource-group checks the Mediator applies to declared operations. A credential operation, which the
///     pipeline does not authorize, uses the same check for its signed-in caller.
/// </summary>
public sealed class ResourceGroupAuthorizer(
    ITenantPermissionEvaluator permissions,
    TenantPermissionCatalog catalog,
    ResourceGroupLocators locators,
    AuthorizedNames authorizedNames,
    IServiceProvider services
)
{
    public Task<ResourceGroupAccess> AuthorizeResourceAsync<TResource>(
        string resourceId,
        string permission,
        CancellationToken cancellationToken)
        where TResource : ITenantOwned => AuthorizeResourceAsync(
        typeof(TResource),
        resourceId,
        permission,
        cancellationToken);

    public Task<ResourceGroupAccess> AuthorizeResourceAsync(
        Type resourceType,
        string resourceId,
        string permission,
        CancellationToken cancellationToken) => AuthorizeAsync(
        locators.Find(resourceType) ?? throw new InvalidOperationException(
            $"Resource type '{resourceType.FullName}' has no registered resource-group locator."),
        resourceId,
        permission,
        cancellationToken);

    /// <summary>
    ///     The kinds in a request that no locator finds by name. The Mediator rejects them before it looks for any
    ///     resource, so this answer never depends on what exists.
    /// </summary>
    public IReadOnlyList<ResourceGroupTargetTypeUnknown> UnknownKindsOf(ITenantOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var kinds = new List<(string Kind, string Field)>();
        if (operation is ITenantResourceByKindOperation primary)
            kinds.Add((primary.PrimaryResource.Kind ?? "", primary.PrimaryResourceKindField));
        if (operation is ITenantMultiResourceOperation multi)
            kinds.AddRange(
                multi.AdditionalTargets
                    .Where(target => target.ResourceKind is not null)
                    .Select(target => (target.ResourceKind!, target.Field!)));
        return kinds.Where(item => locators.FindKind(item.Kind) is not { FindsByName: true })
            .Select(item => new ResourceGroupTargetTypeUnknown(item.Kind, item.Field))
            .ToArray();
    }

    /// <summary>
    ///     Checks an additional target. A target whose named type or kind the request chose and no feature registered is
    ///     rejected as invalid input; one the server chose is a server error, like a typed target without a locator. For
    ///     a target given by name, the resource that was authorized is recorded for <paramref name="operation" />.
    /// </summary>
    public Task<ResourceTargetAccess> AuthorizeTargetAsync(
        ITenantOperation operation,
        ResourceTarget target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(target);
        return AuthorizeTargetAsync(
            operation,
            target,
            resource => authorizedNames.RecordTarget(operation, target, resource),
            cancellationToken);
    }

    /// <summary>
    ///     Checks the primary target of an <see cref="ITenantResourceByKindOperation" /> with the operation's own
    ///     permission and records the resource that was authorized.
    /// </summary>
    public Task<ResourceTargetAccess> AuthorizeResourceByKindAsync(
        ITenantResourceByKindOperation operation,
        string permission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return AuthorizeTargetAsync(
            operation,
            ResourceTarget.ByKind(operation.PrimaryResource, permission, operation.PrimaryResourceKindField),
            resource => authorizedNames.Record(operation, resource),
            cancellationToken);
    }

    private async Task<ResourceTargetAccess> AuthorizeTargetAsync(
        ITenantOperation operation,
        ResourceTarget target,
        Action<AuthorizedResource> record,
        CancellationToken cancellationToken)
    {
        ResourceGroupLocatorRegistration registration;
        if (target.ResourceType is { } type)
            registration = locators.Find(type) ?? throw new InvalidOperationException(
                $"Resource type '{type.FullName}' has no registered resource-group locator.");
        else if (target.ResourceKind is { } kind)
        {
            if (locators.FindKind(kind) is not { FindsByName: true } byKind)
                return new ResourceGroupTargetTypeUnknown(kind, target.Field!);
            registration = byKind;
        }
        else if (locators.FindNamed(target.ResourceTypeName ?? "") is { } found)
            registration = found;
        else if (target.Field is { } field)
            return new ResourceGroupTargetTypeUnknown(target.ResourceTypeName ?? "", field);
        else
            throw new InvalidOperationException(
                $"Resource type '{target.ResourceTypeName}' has no registered named resource-group locator.");

        var permission = target.Permission ?? registration.Named?.PermissionFor(target.Access!.Value) ??
            throw new InvalidOperationException(
                $"Resource type '{registration.ResourceType.FullName}' has no registered name and permissions.");
        if (catalog.ScopeOf(permission) != TenantPermissionScope.ResourceGroup)
            throw new InvalidOperationException(
                $"Additional target permission '{permission}' is not a declared resource-group permission.");
        var access = target.ResourceName is { } name
            ? await AuthorizeByNameAsync(
                operation,
                registration,
                name,
                "resourceName",
                permission,
                id => record(new AuthorizedResource(registration.Named!.Name, id)),
                cancellationToken)
            : await AuthorizeAsync(registration, target.ResourceId, permission, cancellationToken);
        return access switch
        {
            ResourceGroupAccessGranted granted => granted,
            ResourceGroupResourceNotFound notFound => notFound,
            ResourceGroupPermissionRequired required => required,
        };
    }

    private async Task<ResourceGroupAccess> AuthorizeAsync(
        ResourceGroupLocatorRegistration locator,
        string resourceId,
        string permission,
        CancellationToken cancellationToken)
    {
        var groups = string.IsNullOrWhiteSpace(resourceId)
            ? null
            : await locator.LocateGroupsAsync(services, permissions.ReadScope, resourceId, cancellationToken);
        if (groups is null)
            return new ResourceGroupResourceNotFound(resourceId, locator.NotFound);
        // A resource of several groups needs the permission in each of them.
        return groups.All(group => permissions.Has(permission, group))
            ? new ResourceGroupAccessGranted(groups[0])
            : new ResourceGroupPermissionRequired(permission);
    }

    /// <summary>
    ///     Checks the primary target of an <see cref="ITenantNamedResourceOperation" /> with the operation's own
    ///     permission, like an additional target whose type the request names.
    /// </summary>
    public Task<ResourceTargetAccess> AuthorizeNamedResourceAsync(
        ITenantNamedResourceOperation operation,
        string permission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var target = operation.ResourceTypeField is { } field
            ? ResourceTarget.Named(operation.ResourceType, operation.ResourceId, permission, field)
            : ResourceTarget.KnownNamed(operation.ResourceType, operation.ResourceId, permission);
        return AuthorizeTargetAsync(operation, target, cancellationToken);
    }

    public ResourceGroupAccess AuthorizeResourceGroup(string resourceGroupId, string permission) =>
        permissions.Has(permission, resourceGroupId)
            ? new ResourceGroupAccessGranted(resourceGroupId)
            : new ResourceGroupPermissionRequired(permission);

    /// <summary>Checks the resource that the operation names and records the ID that was authorized.</summary>
    public Task<ResourceGroupAccess> AuthorizeResourceByNameAsync(
        ITenantResourceByNameOperation operation,
        Type resourceType,
        string permission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return AuthorizeByNameAsync(
            operation,
            locators.Find(resourceType),
            operation.ResourceName,
            "resourceName",
            permission,
            id => authorizedNames.Record(operation, id),
            cancellationToken);
    }

    /// <summary>Checks the group that a creation names and records the ID that was authorized.</summary>
    public Task<ResourceGroupAccess> AuthorizeResourceGroupByNameAsync(
        ITenantResourceGroupByNameTarget operation,
        string permission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return AuthorizeByNameAsync(
            operation,
            locators.ResourceGroup,
            operation.ResourceGroupName,
            "resourceGroupName",
            permission,
            id => authorizedNames.Record(operation, id),
            cancellationToken);
    }

    private async Task<ResourceGroupAccess> AuthorizeByNameAsync(
        ITenantOperation operation,
        ResourceGroupLocatorRegistration? locator,
        string name,
        string nameField,
        string permission,
        Action<string> record,
        CancellationToken cancellationToken)
    {
        if (locator is not { FindsByName: true })
            throw new InvalidOperationException(
                $"Operation '{operation.GetType().FullName}' names a target that no registered locator finds by name.");
        var located = string.IsNullOrWhiteSpace(name)
            ? null
            : await locator.LocateGroupsByNameAsync(services, permissions.ReadScope, name, cancellationToken);
        if (located is null)
            return new ResourceGroupResourceNotFound(name ?? "", locator.NotFound with { ResourceIdName = nameField });
        // A resource of several groups needs the permission in each of them.
        if (!located.ResourceGroupIds.All(group => permissions.Has(permission, group)))
            return new ResourceGroupPermissionRequired(permission);
        record(located.ResourceId);
        return new ResourceGroupAccessGranted(located.ResourceGroupIds[0]);
    }

    public bool AuthorizeReadScopedList(string permission) => !permissions.ReadScopeFor(permission).IsEmpty;

    /// <summary>The additional targets of an operation: those its request names, then those stored data identifies.</summary>
    public async Task<IReadOnlyList<ResourceTarget>> AdditionalTargetsAsync(
        object operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var targets = new List<ResourceTarget>();
        if (operation is ITenantMultiResourceOperation multi)
            targets.AddRange(multi.AdditionalTargets);
        if (operation is ITenantStoredTargetsOperation)
        {
            var resolver = locators.FindStoredTargets(operation.GetType()) ?? throw new InvalidOperationException(
                $"Operation '{operation.GetType().FullName}' has no registered stored-target resolver.");
            targets.AddRange(await resolver.Resolve(services, operation, cancellationToken));
        }

        return targets;
    }

    /// <summary>Whether the permission is granted in every group of the tenant, including groups created later.</summary>
    public bool AuthorizeAllResourceGroups(string permission) =>
        permissions.ReadScopeFor(permission).Groups is AllResourceGroups;
}
