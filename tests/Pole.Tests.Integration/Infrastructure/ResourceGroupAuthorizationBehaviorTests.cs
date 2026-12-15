// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;
using Pole.Multitenancy.Primitives;
using Xunit;
using Xunit.Sdk;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>Builds the production tenant authorization behavior around a test resolver and locator.</summary>
internal static class TenantAuthorizationPipeline
{
    public static TenantAuthorizationBehavior<TRequest, string> Create<TRequest>(
        TenantPermissionCatalog catalog,
        ITenantContextAccessor tenantContextAccessor,
        IHttpContextAccessor httpContextAccessor,
        IResourceGroupAccessResolver? resolver = null,
        IReadOnlyDictionary<string, string>? thingGroups = null)
        where TRequest : IMediatorRequest<string>
    {
        var services = new ServiceCollection();
        services.AddSingleton(tenantContextAccessor);
        services.AddSingleton(catalog);
        services.AddSingleton<IResourceGroupAccessResolver>(resolver ?? new TenantWideResourceGroupAccessResolver());
        services.AddScoped<ITenantPermissionEvaluator, TenantPermissionEvaluator>();
        services.AddResourceGroupLocator<Thing, ThingLocator>(ThingLocator.NotFound);
        services.AddSingleton(new ThingGroups(thingGroups ?? new Dictionary<string, string>()));
        var provider = services.BuildServiceProvider().CreateScope().ServiceProvider;
        return new TenantAuthorizationBehavior<TRequest, string>(
            tenantContextAccessor,
            provider.GetRequiredService<ITenantPermissionEvaluator>(),
            catalog,
            provider.GetRequiredService<ResourceGroupAuthorizer>(),
            httpContextAccessor);
    }

    public sealed record Thing(
        string Id,
        string TenantId,
        string ResourceGroupId
    ) : IResourceGroupOwned;

    public sealed record ThingGroups(
        IReadOnlyDictionary<string,
        string> GroupById
    );

    public sealed class ThingLocator(ThingGroups things) : IResourceGroupLocator<Thing>
    {
        public static ResourceNotFoundProblem NotFound { get; } = new("things.not-found", "Thing not found", "thingId");

        public Task<string?> LocateAsync(TenantReadScope scope, string resourceId, CancellationToken cancellationToken) =>
            Task.FromResult(
                things.GroupById.TryGetValue(resourceId, out var group) && scope.Includes(group) ? group : null);
    }
}

/// <summary>The pipeline's resource-group check for each declared target.</summary>
public sealed class ResourceGroupAuthorizationBehaviorTests
{
    private const string Tenant = "tenant-1";
    private const string Read = "test/things.read";
    private const string Write = "test/things.write";
    private const string Manage = "test/things.manage";
    private const string GroupA = "group-a";
    private const string GroupB = "group-b";
    private const string ThingInA = "thing-a";
    private const string ThingInB = "thing-b";

    private static readonly TenantPermissionCatalog Catalog = new(
    [
        new TenantPermissionSet(
            "test/things",
            [
                new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
                new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
                new TenantPermission(Manage, TenantPermissionScope.Tenant, TenantRole.Admin),
            ]),
    ]);

    [Fact]
    public async Task A_located_resource_is_authorized_in_its_group()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member });

        Assert.Equal("handled", await AllowedAsync(new WriteThing(Tenant, ThingInA), TenantRole.Owner, access));
    }

    [Theory]
    [InlineData(ThingInB)]
    [InlineData("missing")]
    public async Task A_hidden_or_missing_resource_is_not_found(string thingId)
    {
        var access = new TestResourceGroupAccess();
        access.Select(Tenant, GroupA);

        var rejection = await RejectedAsync(new WriteThing(Tenant, thingId), TenantRole.Owner, access);

        var notFound = Assert.IsType<TenantResourceNotFound>(rejection);
        Assert.Equal(thingId, notFound.ResourceId);
        Assert.Equal(TenantAuthorizationPipeline.ThingLocator.NotFound, notFound.Problem);
    }

    [Fact]
    public async Task A_visible_resource_is_denied_when_its_group_role_lacks_the_permission()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Viewer });

        Assert.Equal("handled", await AllowedAsync(new ReadThing(Tenant, ThingInA), TenantRole.Owner, access));
        var rejection = await RejectedAsync(new WriteThing(Tenant, ThingInA), TenantRole.Owner, access);
        Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
    }

    /// <summary>A group-scoped operation has no tenant-level check, so a group role alone suffices (#141).</summary>
    [Fact]
    public async Task The_group_role_decides_without_a_tenant_level_check()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member });

        Assert.Equal("handled", await AllowedAsync(new WriteThing(Tenant, ThingInA), TenantRole.Viewer, access));
        Assert.Equal("handled", await AllowedAsync(new CreateThing(Tenant, GroupA), TenantRole.Viewer, access));
    }

    [Fact]
    public async Task A_creation_is_denied_in_a_group_without_the_permission()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Viewer });

        foreach (var group in new[] { GroupA, GroupB })
        {
            var rejection = await RejectedAsync(new CreateThing(Tenant, group), TenantRole.Owner, access);
            Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
        }
    }

    [Fact]
    public async Task A_list_needs_the_permission_in_at_least_one_readable_group()
    {
        var access = new TestResourceGroupAccess();
        access.Select(Tenant);
        var rejection = await RejectedAsync(new ListThings(Tenant), TenantRole.Owner, access);
        Assert.Equal(Read, Assert.IsType<TenantPermissionRequired>(rejection).Permission);

        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupB] = TenantRole.Viewer });
        Assert.Equal("handled", await AllowedAsync(new ListThings(Tenant), TenantRole.Owner, access));
    }

    [Fact]
    public async Task Production_coverage_answers_with_the_tenant_role()
    {
        var resolver = new TenantWideResourceGroupAccessResolver();

        Assert.Equal("handled", await AllowedAsync(new ListThings(Tenant), TenantRole.Viewer, resolver));
        Assert.Equal("handled", await AllowedAsync(new WriteThing(Tenant, ThingInB), TenantRole.Member, resolver));
        Assert.IsType<TenantPermissionRequired>(
            await RejectedAsync(new WriteThing(Tenant, ThingInB), TenantRole.Viewer, resolver));
        Assert.IsType<TenantResourceNotFound>(
            await RejectedAsync(new WriteThing(Tenant, "missing"), TenantRole.Owner, resolver));
    }

    /// <summary>Only a pending feature may fall back to the tenant role; any other undeclared operation fails closed.</summary>
    [Theory]
    [InlineData(TenantRole.Viewer)]
    [InlineData(TenantRole.Owner)]
    public async Task An_undeclared_group_scoped_operation_outside_the_pending_list_fails_closed(TenantRole role)
    {
        Assert.False(OperationAccess.IsResourceGroupTargetPending(typeof(UndeclaredWrite)));

        var rejection = await RejectedAsync(
            new UndeclaredWrite(Tenant),
            role,
            new TenantWideResourceGroupAccessResolver());

        Assert.Equal(nameof(UndeclaredWrite), Assert.IsType<OperationAccessUndeclared>(rejection).Operation);
    }

    [Fact]
    public async Task A_list_is_denied_when_no_readable_group_grants_its_permission()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Viewer });

        Assert.Equal("handled", await AllowedAsync(new ListThings(Tenant), TenantRole.Owner, access));
        var rejection = await RejectedAsync(new ListWritableThings(Tenant), TenantRole.Owner, access);
        Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
    }

    [Fact]
    public async Task Several_targets_are_rejected_as_undeclared_access()
    {
        Assert.IsType<OperationAccessUndeclared>(
            await RejectedAsync(new AmbiguousThing(Tenant, ThingInA, GroupA), TenantRole.Owner));
    }

    private static async Task<string> AllowedAsync<TRequest>(
        TRequest request,
        TenantRole role,
        IResourceGroupAccessResolver? resolver = null)
        where TRequest : IMediatorRequest<string>
    {
        var result = await Behavior<TRequest>(role, resolver).Handle(request, Handled, CancellationToken.None);
        return result.Match(value => value, rejected => rejected.Reason.ToString()!);
    }

    private static async Task<IMediatorRejection> RejectedAsync<TRequest>(
        TRequest request,
        TenantRole role,
        IResourceGroupAccessResolver? resolver = null)
        where TRequest : IMediatorRequest<string>
    {
        var result = await Behavior<TRequest>(role, resolver).Handle(request, MustNotRun, CancellationToken.None);
        return result switch
        {
            string value => throw new XunitException($"Expected a pipeline rejection, but received '{value}'."),
            PipelineRejected rejected => rejected.Reason,
        };
    }

    private static TenantAuthorizationBehavior<TRequest, string> Behavior<TRequest>(
        TenantRole role,
        IResourceGroupAccessResolver? resolver)
        where TRequest : IMediatorRequest<string> => TenantAuthorizationPipeline.Create<TRequest>(
        Catalog,
        new TenantContextAccessor { Current = new TenantContext(Tenant, "Tenant 1", role) },
        new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([], "test")) },
        },
        resolver,
        new Dictionary<string, string> { [ThingInA] = GroupA, [ThingInB] = GroupB });

    private static Task<MediatorResult<string>> Handled() => Task.FromResult<MediatorResult<string>>("handled");

    private static Task<MediatorResult<string>> MustNotRun() => throw new XunitException("Handler must not execute.");

    [RequiresTenantPermission(Read)]
    private sealed record ReadThing(
        string TenantId,
        string ThingId
    ) : IMediatorRequest<string>, ITenantResourceOperation<TenantAuthorizationPipeline.Thing>
    {
        string ITenantResourceOperation<TenantAuthorizationPipeline.Thing>.ResourceId => ThingId;
    }

    [RequiresTenantPermission(Write)]
    private sealed record WriteThing(
        string TenantId,
        string ThingId
    ) : IMediatorRequest<string>, ITenantResourceOperation<TenantAuthorizationPipeline.Thing>
    {
        string ITenantResourceOperation<TenantAuthorizationPipeline.Thing>.ResourceId => ThingId;
    }

    [RequiresTenantPermission(Write)]
    private sealed record CreateThing(
        string TenantId,
        string ResourceGroupId
    ) : IMediatorRequest<string>, ITenantResourceGroupTarget;

    [RequiresTenantPermission(Read)]
    private sealed record ListThings(string TenantId) : IMediatorRequest<string>, ITenantReadScopedOperation;

    [RequiresTenantPermission(Write)]
    private sealed record ListWritableThings(string TenantId) : IMediatorRequest<string>, ITenantReadScopedOperation;

    [RequiresTenantPermission(Write)]
    private sealed record UndeclaredWrite(string TenantId) : IMediatorRequest<string>, ITenantOperation;

    [RequiresTenantPermission(Write)]
    private sealed record AmbiguousThing(
        string TenantId,
        string ThingId,
        string ResourceGroupId
    ) : IMediatorRequest<string>, ITenantResourceOperation<TenantAuthorizationPipeline.Thing>, ITenantResourceGroupTarget
    {
        string ITenantResourceOperation<TenantAuthorizationPipeline.Thing>.ResourceId => ThingId;
    }
}
