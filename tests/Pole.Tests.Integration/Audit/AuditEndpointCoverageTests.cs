// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Xunit;

namespace Pole.Tests.Integration.Audit;

public sealed class AuditEndpointCoverageTests
{
    [Fact]
    public async Task Every_mutating_endpoint_declares_registered_audit_actions_or_an_exemption()
    {
        var (endpoints, isRegistered) = await AuditEndpointCoverage.ComposeProductionHost();

        var report = AuditEndpointCoverage.Check(endpoints, isRegistered, AuditEndpointAllowlist.Entries);

        Assert.True(report.IsClean, report.ToString());
    }

    [Fact]
    public async Task Undeclared_endpoint_fails_the_check()
    {
        // A mutating endpoint added to the production graph without a declaration.
        const string endpointName = "UndeclaredSample";
        var (endpoints, isRegistered) = await AuditEndpointCoverage.ComposeProductionHost();
        var undeclared = await Map(app => app.MapPost("/undeclared", () => Results.Ok()).WithName(endpointName));

        var report = AuditEndpointCoverage.Check(
            [.. endpoints, .. undeclared],
            isRegistered,
            AuditEndpointAllowlist.Entries);

        Assert.Equal([endpointName], report.Undeclared);
    }

    [Fact]
    public async Task Fsharp_endpoint_declarations_are_read_and_checked_against_the_catalog()
    {
        var (endpoints, isRegistered) = await AuditEndpointCoverage.ComposeProductionHost();

        var report = AuditEndpointCoverage.Check(
            endpoints,
            actionId => isRegistered(actionId) && !actionId.StartsWith("pole/postgresql.", StringComparison.Ordinal),
            AuditEndpointAllowlist.Entries);

        Assert.Contains("DeletePostgresCluster -> pole/postgresql.deletion-requested", report.UnknownActions);
        Assert.Contains(
            "GetPostgresClusterConnectionString -> pole/postgresql.connection-string-read",
            report.UnknownActions);
    }

    [Fact]
    public async Task Stale_allowlist_entry_fails_the_check()
    {
        var (endpoints, isRegistered) = await AuditEndpointCoverage.ComposeProductionHost();
        var allowlist = AuditEndpointAllowlist.Entries.Append("RemovedEndpoint").ToHashSet();

        var report = AuditEndpointCoverage.Check(endpoints, isRegistered, allowlist);

        Assert.Equal(["RemovedEndpoint"], report.StaleAllowlistEntries);
    }

    [Fact]
    public async Task Declared_actions_and_exemptions_satisfy_the_check_only_with_registered_ids()
    {
        var endpoints = await Map(app =>
        {
            app.MapPost("/declared", () => Results.Ok()).WithName("Declared").WithAuditActions("pole/test.created");
            app.MapPost("/unknown", () => Results.Ok()).WithName("Unknown").WithAuditActions("pole/test.unknown");
            app.MapDelete("/exempt", () => Results.Ok()).WithName("Exempt").WithoutAudit("Changes no state.");
            app.MapGet("/credential", () => Results.Ok()).WithName("Credential").WithAuditActions("pole/test.read");
            app.MapPut("/both", () => Results.Ok())
                .WithName("Both")
                .WithAuditActions("pole/test.created")
                .WithoutAudit("Contradicts its actions.");
            app.MapPatch("/missing", () => Results.Ok()).WithName("Missing");
            app.MapGet("/read", () => Results.Ok()).WithName("Read");
        });

        var report = AuditEndpointCoverage.Check(
            endpoints,
            actionId => actionId is "pole/test.created" or "pole/test.read",
            new HashSet<string>());

        Assert.Equal(["Missing"], report.Undeclared);
        Assert.Equal(["Unknown -> pole/test.unknown"], report.UnknownActions);
        Assert.Equal(["Both"], report.Conflicting);
        Assert.Empty(report.StaleAllowlistEntries);
    }

    private static async Task<RouteEndpoint[]> Map(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder();
        await using var app = builder.Build();
        map(app);
        return ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .ToArray();
    }
}
