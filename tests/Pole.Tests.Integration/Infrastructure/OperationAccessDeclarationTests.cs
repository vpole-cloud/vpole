// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;
using Pole.Multitenancy.Primitives;
using Pole.Tests.FSharpFixtures;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>The endpoint convention rejects missing or invalid access declarations in C# and F#.</summary>
public sealed class OperationAccessDeclarationTests
{
    private const string ReadPermission = "test/fixtures.read";
    private const string GroupPermission = "test/fixtures.group.write";

    private static readonly TenantPermissionSet Fixtures = new(
        "test/fixtures",
        [
            new TenantPermission(ReadPermission, TenantPermissionScope.Tenant, TenantRole.Viewer),
            new TenantPermission(GroupPermission, TenantPermissionScope.ResourceGroup, TenantRole.Member),
        ]);

    [Fact]
    public async Task ValidCSharpAndFSharpDeclarationsBuild()
    {
        await using var app = await StartAsync(api =>
        {
            api.MapGet("/cs", ([AsParameters] DeclaredRequest request) => request.TenantId);
            api.MapGet("/fs", ([AsParameters] DeclaredFSharpRequest request) => request.TenantId);
            api.MapGet("/platform-fs", ([AsParameters] PlatformFSharpRequest _) => "ok").WithoutTenantContext();
        });

        Assert.Equal(3, Endpoints(app).Length);
    }

    [Fact]
    public async Task CSharpTenantOperationWithoutPermissionPreventsStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(api =>
            api.MapGet("/cs", ([AsParameters] UndeclaredRequest request) => request.TenantId)));

        Assert.Contains("declares no required permission", error.Message);
    }

    [Fact]
    public async Task FSharpTenantOperationWithoutPermissionPreventsStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(api =>
            api.MapGet("/fs", ([AsParameters] UndeclaredFSharpRequest request) => request.TenantId)));

        Assert.Contains(nameof(UndeclaredFSharpRequest), error.Message);
        Assert.Contains("declares no required permission", error.Message);
    }

    [Fact]
    public async Task APermissionMissingFromTheCatalogPreventsStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(api =>
            api.MapGet("/cs", ([AsParameters] UnknownPermissionRequest request) => request.TenantId)));

        Assert.Contains("undeclared permission 'test/fixtures.unknown'", error.Message);
    }

    [Fact]
    public async Task AnUnclassifiedRequestPreventsStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(api =>
            api.MapGet("/cs", ([AsParameters] UnclassifiedRequest _) => "ok").WithoutTenantContext()));

        Assert.Contains("declares no access classification", error.Message);
    }

    [Fact]
    public async Task SeveralClassificationsPreventStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(api =>
            api.MapGet("/cs", ([AsParameters] AmbiguousRequest request) => request.TenantId)));

        Assert.Contains("several access classifications", error.Message);
    }

    [Fact]
    public async Task APermissionOnANonTenantOperationPreventsStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(api =>
            api.MapGet("/fs", ([AsParameters] MisplacedPermissionFSharpRequest _) => "ok").WithoutTenantContext()));

        Assert.Contains("is not a tenant operation", error.Message);
    }

    /// <summary>The pipeline does not enforce a credential operation's attribute, so declaring one is refused.</summary>
    [Fact]
    public async Task APermissionOnACredentialOperationPreventsStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(api =>
            api.MapGet("/cs", ([AsParameters] CredentialPermissionRequest _) => "ok").WithoutTenantContext()));

        Assert.Contains("is not a tenant operation", error.Message);
    }

    [Fact]
    public async Task DeclaredResourceGroupTargetsBuild()
    {
        await using var app = await StartAsync(api =>
        {
            api.MapGet("/resource/{Id}", ([AsParameters] GroupResourceRequest request) => request.TenantId);
            api.MapPost("/group", ([AsParameters] GroupTargetRequest request) => request.TenantId);
            api.MapGet("/list", ([AsParameters] GroupListRequest request) => request.TenantId);
            api.MapPost("/all-groups", ([AsParameters] AllGroupsRequest request) => request.TenantId);
            api.MapPost("/multi/{Id}", ([AsParameters] MultiResourceRequest request) => request.TenantId);
            api.MapDelete("/stored/{Id}", ([AsParameters] StoredTargetsRequest request) => request.TenantId);
        });

        Assert.Equal(6, Endpoints(app).Length);
    }

    [Fact]
    public async Task AdditionalTargetsWithoutAPrimaryTargetPreventStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(api =>
            api.MapPost("/cs", ([AsParameters] UnanchoredTargetsRequest request) => request.TenantId)));

        Assert.Contains(nameof(UnanchoredTargetsRequest), error.Message);
        Assert.Contains("without a primary resource-group target", error.Message);
    }

    [Fact]
    public async Task StoredTargetsWithoutAResolverPreventStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(api => api.MapDelete(
            "/cs/{Id}",
            ([AsParameters] UnresolvedStoredTargetsRequest request) => request.TenantId)));

        Assert.Contains("no stored-target resolver is registered", error.Message);
    }

    [Fact]
    public async Task ANamedResourceTypeWithATenantScopedPermissionPreventsStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(
            _ => { },
            register: services => services.AddResourceGroupLocator<Unlocated, UnlocatedLocator>(
                new("unlocated.not-found", "Not found", "id"),
                new NamedResourceType("test/unlocated", ReadPermission, GroupPermission))));

        Assert.Contains(
            $"permission '{ReadPermission}', which is not a declared resource-group permission",
            error.Message);
    }

    [Fact]
    public async Task AResourceGroupPermissionWithoutATargetPreventsStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(api =>
            api.MapGet("/cs", ([AsParameters] UntargetedGroupRequest request) => request.TenantId)));

        Assert.Contains(nameof(UntargetedGroupRequest), error.Message);
        Assert.Contains("declares no resource-group target", error.Message);
    }

    [Fact]
    public async Task ATargetOnATenantScopedPermissionPreventsStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(api => api.MapGet(
            "/cs",
            ([AsParameters] TenantScopedTargetRequest request) => request.TenantId)));

        Assert.Contains($"permission '{ReadPermission}' is not resource-group-scoped", error.Message);
    }

    [Fact]
    public async Task ATargetedResourceWithoutALocatorPreventsStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(api => api.MapGet(
            "/cs/{Id}",
            ([AsParameters] UnlocatedResourceRequest request) => request.TenantId)));

        Assert.Contains("has no registered resource-group locator", error.Message);
    }

    [Fact]
    public async Task SeveralResourceGroupTargetsPreventStartup()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(api =>
            api.MapPost("/cs/{Id}", ([AsParameters] SeveralTargetsRequest request) => request.TenantId)));

        Assert.Contains("declares several resource-group targets", error.Message);
    }

    [Fact]
    public async Task AnInvalidCatalogPreventsStartup()
    {
        var duplicate = new TenantPermissionSet(
            "test/fixtures",
            [new TenantPermission("test/fixtures.write", TenantPermissionScope.Tenant, TenantRole.Member)]);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(_ => { }, duplicate));

        Assert.Contains("declared by more than one owner", error.Message);
    }

    private static Endpoint[] Endpoints(WebApplication app) =>
        ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).ToArray();

    private static Task<WebApplication> StartAsync(Action<RouteGroupBuilder> map, params TenantPermissionSet[] extra) =>
        StartAsync(map, null, extra);

    private static async Task<WebApplication> StartAsync(
        Action<RouteGroupBuilder> map,
        Action<IServiceCollection>? register,
        params TenantPermissionSet[] extra)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddTenantPermissions(Fixtures);
        builder.Services.AddResourceGroupLocator<Fixture, FixtureLocator>(
            new("fixtures.not-found", "Not found", "id"),
            new NamedResourceType("test/fixture", GroupPermission, GroupPermission));
        builder.Services.AddStoredResourceTargets<StoredTargetsRequest, StoredTargets>();
        register?.Invoke(builder.Services);
        foreach (var set in extra)
            builder.Services.AddTenantPermissions(set);
        var app = builder.Build();
        map(app.MapGroup("").RequireTenantContext());
        try
        {
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return app;
    }

    [RequiresTenantPermission(ReadPermission)]
    private sealed record DeclaredRequest(
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantOperation;

    private sealed record UndeclaredRequest(
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantOperation;

    [RequiresTenantPermission("test/fixtures.unknown")]
    private sealed record UnknownPermissionRequest(
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantOperation;

    [RequiresTenantPermission(ReadPermission)]
    private sealed record CredentialPermissionRequest(
        [FromQuery] string? Name
    ) : IMediatorRequest<string>, ICredentialOperation;

    private sealed record UnclassifiedRequest(
        [FromQuery] string? Name
    ) : IMediatorRequest<string>;

    private sealed record Fixture(
        string TenantId,
        string ResourceGroupId
    ) : IResourceGroupOwned;

    private sealed record Unlocated(
        string TenantId,
        string ResourceGroupId
    ) : IResourceGroupOwned;

    private sealed class FixtureLocator : IResourceGroupLocator<Fixture>
    {
        public Task<string?> LocateAsync(
            TenantReadScope scope,
            string resourceId,
            CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    [RequiresTenantPermission(GroupPermission)]
    private sealed record GroupResourceRequest(
        [FromRoute] string Id,
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantResourceOperation<Fixture>
    {
        string ITenantResourceOperation<Fixture>.ResourceId => Id;
    }

    [RequiresTenantPermission(GroupPermission)]
    private sealed record GroupTargetRequest(
        [FromQuery] string ResourceGroupId,
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantResourceGroupTarget;

    [RequiresTenantPermission(GroupPermission)]
    private sealed record GroupListRequest(
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantReadScopedOperation;

    [RequiresTenantPermission(GroupPermission)]
    private sealed record UntargetedGroupRequest(
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantOperation;

    [RequiresTenantPermission(ReadPermission)]
    private sealed record TenantScopedTargetRequest(
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantReadScopedOperation;

    [RequiresTenantPermission(GroupPermission)]
    private sealed record UnlocatedResourceRequest(
        [FromRoute] string Id,
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantResourceOperation<Unlocated>
    {
        string ITenantResourceOperation<Unlocated>.ResourceId => Id;
    }

    [RequiresTenantPermission(GroupPermission)]
    private sealed record SeveralTargetsRequest(
        [FromRoute] string Id,
        [FromQuery] string ResourceGroupId,
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantResourceOperation<Fixture>, ITenantResourceGroupTarget
    {
        string ITenantResourceOperation<Fixture>.ResourceId => Id;
    }

    [RequiresTenantPermission(GroupPermission)]
    private sealed record AllGroupsRequest(
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantAllResourceGroupsOperation;

    [RequiresTenantPermission(GroupPermission)]
    private sealed record MultiResourceRequest(
        [FromRoute] string Id,
        [FromQuery] string OtherType,
        [FromQuery] string OtherId,
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantResourceByIdOperation<Fixture>, ITenantMultiResourceOperation
    {
        public IEnumerable<ResourceTarget> AdditionalTargets =>
            [ResourceTarget.Named(OtherType, OtherId, ResourceAccess.Write, nameof(OtherType))];
    }

    [RequiresTenantPermission(GroupPermission)]
    private sealed record StoredTargetsRequest(
        [FromRoute] string Id,
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantResourceByIdOperation<Fixture>, ITenantStoredTargetsOperation;

    private sealed class StoredTargets : IStoredResourceTargets<StoredTargetsRequest>
    {
        public Task<IReadOnlyList<ResourceTarget>> ResolveAsync(
            StoredTargetsRequest operation,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ResourceTarget>>([]);
    }

    [RequiresTenantPermission(GroupPermission)]
    private sealed record UnresolvedStoredTargetsRequest(
        [FromRoute] string Id,
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantResourceByIdOperation<Fixture>, ITenantStoredTargetsOperation;

    [RequiresTenantPermission(GroupPermission)]
    private sealed record UnanchoredTargetsRequest(
        [FromQuery] string OtherId,
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantMultiResourceOperation
    {
        public IEnumerable<ResourceTarget> AdditionalTargets => [ResourceTarget.Of<Fixture>(OtherId, GroupPermission)];
    }

    private sealed class UnlocatedLocator : IResourceGroupLocator<Unlocated>
    {
        public Task<string?> LocateAsync(
            TenantReadScope scope,
            string resourceId,
            CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    [RequiresTenantPermission(ReadPermission)]
    private sealed record AmbiguousRequest(
        [FromTenantHeader] string TenantId
    ) : IMediatorRequest<string>, ITenantOperation, ISelfServiceOperation;
}
