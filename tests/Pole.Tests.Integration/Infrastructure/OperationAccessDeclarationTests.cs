// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;
using Pole.Tests.FSharpFixtures;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>The endpoint convention rejects missing or invalid access declarations in C# and F#.</summary>
public sealed class OperationAccessDeclarationTests
{
    private const string ReadPermission = "test/fixtures.read";

    private static readonly TenantPermissionSet Fixtures = new(
        "test/fixtures",
        [new TenantPermission(ReadPermission, TenantPermissionScope.ResourceGroup, TenantRole.Viewer)]);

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

    private static async Task<WebApplication> StartAsync(
        Action<RouteGroupBuilder> map,
        params TenantPermissionSet[] extra)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddTenantPermissions(Fixtures);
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
    private sealed record DeclaredRequest([FromTenantHeader] string TenantId) : IMediatorRequest<string>, ITenantOperation;

    private sealed record UndeclaredRequest([FromTenantHeader] string TenantId)
        : IMediatorRequest<string>, ITenantOperation;

    [RequiresTenantPermission("test/fixtures.unknown")]
    private sealed record UnknownPermissionRequest([FromTenantHeader] string TenantId)
        : IMediatorRequest<string>, ITenantOperation;

    [RequiresTenantPermission(ReadPermission)]
    private sealed record CredentialPermissionRequest([FromQuery] string? Name)
        : IMediatorRequest<string>, ICredentialOperation;

    private sealed record UnclassifiedRequest([FromQuery] string? Name) : IMediatorRequest<string>;

    [RequiresTenantPermission(ReadPermission)]
    private sealed record AmbiguousRequest([FromTenantHeader] string TenantId)
        : IMediatorRequest<string>, ITenantOperation, ISelfServiceOperation;
}
