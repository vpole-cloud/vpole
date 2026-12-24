// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Playwright;

namespace Pole.Tests.E2E.Infrastructure;

/// <summary>
/// Addresses of console pages and the menu that opens them: <c>/{view}[/{resource}[/{section}]]</c>. They never name a tenant, because
/// the tenant belongs to the browser tab.
/// </summary>
internal static class ConsoleAddress
{
    /// <summary>What <see cref="Page" /> returns for the list of a view.</summary>
    public const string List = "";

    /// <summary>The page that creates a resource.</summary>
    public const string New = "new";

    public static string ConsoleUrl(
        this PoleE2EFixture fixture,
        string view,
        string page = List,
        string? section = null) => new Uri(
        fixture.FrontendBaseAddress,
        string.Join('/', new[] { view, page, section }.Where(part => !string.IsNullOrEmpty(part)))).ToString();

    /// <summary>The part after the view: a resource ID, <see cref="New" /> or <see cref="List" />.</summary>
    public static string Page(string url) =>
        Uri.UnescapeDataString(Segments(url).ElementAtOrDefault(1) ?? List);

    /// <summary>The section that the address names, or null when it opens the first one.</summary>
    public static string? Section(string url) => Segments(url).ElementAtOrDefault(2);

    /// <summary>An entry of the console menu. Pages can link to the same view under the same name.</summary>
    public static ILocator MenuEntry(this IPage page, string name) => page
        .GetByRole(AriaRole.Navigation, new PageGetByRoleOptions { Name = "Primary", Exact = true })
        .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = name, Exact = true });

    /// <summary>
    /// Makes a tenant the choice of this browser tab before the console opens an address in it. Tests that
    /// check the switch itself select the tenant in the console.
    /// </summary>
    public static async Task UseTenantAsync(
        this PoleE2EFixture fixture,
        IPage page,
        TestUser user,
        string tenantId)
    {
        var origin = fixture.FrontendBaseAddress.GetLeftPart(UriPartial.Authority);
        var key = $"pole.tabTenant.{user.KeycloakUserId}";
        if (page.Url.StartsWith(origin, StringComparison.Ordinal))
            await page.EvaluateAsync("([key, tenant]) => sessionStorage.setItem(key, tenant)", new[] { key, tenantId });
        else
            // A tab that has not opened the console yet has no storage for its origin.
            await page.AddInitScriptAsync(
                $"if (location.origin === '{origin}') sessionStorage.setItem('{key}', sessionStorage.getItem('{key}') ?? '{tenantId}')");
    }

    private static string[] Segments(string url) =>
        new Uri(url).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
}
