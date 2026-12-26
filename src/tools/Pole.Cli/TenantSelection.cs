// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Cli.Api;

namespace Pole.Cli;

internal abstract record TenantSelectionResult;

internal sealed record TenantSelectionFound(
    TenantDto Tenant
) : TenantSelectionResult;

internal sealed record TenantSelectionAmbiguous(
    IReadOnlyList<TenantDto> Matches
) : TenantSelectionResult;

internal sealed record TenantSelectionNotFound : TenantSelectionResult;

internal static class TenantSelection
{
    /// <summary>Finds a tenant by its name or ID. An ID that is also another tenant's name matches both.</summary>
    public static TenantSelectionResult Resolve(string input, IReadOnlyList<TenantDto> tenants) => ToResult(
        tenants.Where(tenant => string.Equals(tenant.Id, input, StringComparison.Ordinal) ||
                string.Equals(tenant.Name, input, StringComparison.Ordinal))
            .ToArray());

    public static TenantSelectionResult ResolveId(string id, IReadOnlyList<TenantDto> tenants) => ToResult(
        tenants.Where(tenant => string.Equals(tenant.Id, id, StringComparison.Ordinal)).ToArray());

    public static NameLabels<TenantDto> Labels(IReadOnlyList<TenantDto> tenants) => new(
        tenants,
        tenant => tenant.Name,
        tenant => tenant.Id);

    /// <summary>The command that selects one of these tenants, with placeholders instead of their names.</summary>
    public static string Hint(IReadOnlyList<TenantDto> choices, NameLabels<TenantDto> labels)
    {
        var withId = choices.Count(labels.NeedsId);
        if (withId == 0)
            return "Run 'pole tenant select <name>'.";
        return withId == choices.Count
            ? "Run 'pole tenant select --id <id>'."
            : "Run 'pole tenant select <name>', or 'pole tenant select --id <id>' where an ID is shown.";
    }

    private static TenantSelectionResult ToResult(IReadOnlyList<TenantDto> matches) => matches.Count switch
    {
        0 => new TenantSelectionNotFound(),
        1 => new TenantSelectionFound(matches[0]),
        _ => new TenantSelectionAmbiguous(matches),
    };
}
