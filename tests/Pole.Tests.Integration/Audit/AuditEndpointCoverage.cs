// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Application.Records;
using Pole.Features.Realtime.Application;
using Pole.Platform.Hosting;
using Pole.Server.Extensions;

namespace Pole.Tests.Integration.Audit;

internal sealed record AuditCoverageReport(
    IReadOnlyList<string> Undeclared,
    IReadOnlyList<string> StaleAllowlistEntries,
    IReadOnlyList<string> UnknownActions,
    IReadOnlyList<string> Conflicting
)
{
    public bool IsClean => Undeclared.Count == 0 && StaleAllowlistEntries.Count == 0 && UnknownActions.Count == 0 &&
        Conflicting.Count == 0;

    public override string ToString() =>
        $"Undeclared: [{string.Join(", ", Undeclared)}]; " +
        $"stale allowlist entries: [{string.Join(", ", StaleAllowlistEntries)}]; " +
        $"unknown actions: [{string.Join(", ", UnknownActions)}]; " +
        $"both actions and exemption: [{string.Join(", ", Conflicting)}]";
}

/// <summary>
///     Checks that every mutating endpoint of a host declares its audit actions or an exemption, and that
///     every declared action is registered. GET endpoints that return credentials or change state cannot be
///     found by method; their feature tests check them, and this check still validates any IDs they declare.
/// </summary>
internal static class AuditEndpointCoverage
{
    private static readonly HashSet<string> MutatingMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        HttpMethods.Post, HttpMethods.Put, HttpMethods.Patch, HttpMethods.Delete,
    };

    public static AuditCoverageReport Check(
        IReadOnlyList<RouteEndpoint> endpoints,
        Func<string, bool> isRegistered,
        IReadOnlySet<string> allowlist)
    {
        var undeclared = new SortedSet<string>(StringComparer.Ordinal);
        var unknown = new SortedSet<string>(StringComparer.Ordinal);
        var conflicting = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in endpoints)
        {
            var actions = endpoint.Metadata.GetMetadata<AuditActionsMetadata>();
            var exemption = endpoint.Metadata.GetMetadata<AuditExemptionMetadata>();
            if (actions is not null && exemption is not null)
                conflicting.Add(Key(endpoint));

            foreach (var actionId in actions?.ActionIds ?? [])
                if (!isRegistered(actionId))
                    unknown.Add($"{Key(endpoint)} -> {actionId}");

            if (actions is null && exemption is null && IsMutating(endpoint))
                undeclared.Add(Key(endpoint));
        }

        return new AuditCoverageReport(
            undeclared.Where(key => !allowlist.Contains(key)).ToArray(),
            allowlist.Where(key => !undeclared.Contains(key)).Order(StringComparer.Ordinal).ToArray(),
            unknown.ToArray(),
            conflicting.ToArray());
    }

    /// <summary>The endpoint name, or its methods and route when it has none.</summary>
    public static string Key(RouteEndpoint endpoint) =>
        endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName ??
        $"{string.Join(",", endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])} " +
        endpoint.RoutePattern.RawText;

    /// <summary>
    ///     Composes the production endpoint graph and both action catalogs without infrastructure. An endpoint may
    ///     declare tenant and platform actions; each must be registered in one of the catalogs.
    /// </summary>
    public static async Task<(RouteEndpoint[] Endpoints, Func<string, bool> IsRegistered)> ComposeProductionHost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Realtime:Enabled"] = "true",
                ["Realtime:AllowedOrigins:0"] = "https://console.example.test",
            });
        // The platform's realtime Redis wiring needs infrastructure; enable only the realtime endpoints.
        var withoutRealtimeInfrastructure = new ConfigurationBuilder()
            .AddConfiguration(builder.Configuration)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Realtime:Enabled"] = "false" })
            .Build();
        builder.Services
            .AddPolePlatform(withoutRealtimeInfrastructure, [], [], [])
            .AddServiceFeatures(builder.Configuration)
            .AddRealtimeFeature(builder.Configuration, development: false);
        await using var app = builder.Build();
        app.MapApiEndpoints();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .ToArray();
        var tenant = app.Services.GetRequiredService<TenantAuditActionCatalog>();
        var platform = app.Services.GetRequiredService<PlatformAuditActionCatalog>();
        return (endpoints, actionId => tenant.IsRegistered(actionId) || platform.IsRegistered(actionId));
    }

    private static bool IsMutating(RouteEndpoint endpoint) =>
        endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Any(MutatingMethods.Contains) == true;
}
