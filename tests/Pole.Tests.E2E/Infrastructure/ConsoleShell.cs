// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Playwright;

namespace Pole.Tests.E2E.Infrastructure;

/// <summary>
/// The parts of the console around every page: the navigation and the tenant menu above it. A narrow screen keeps
/// both in a drawer.
/// </summary>
internal static class ConsoleShell
{
    private static ILocator Navigation(IPage page) => page.GetByRole(
        AriaRole.Navigation,
        new PageGetByRoleOptions { Name = "Primary", Exact = true });

    /// <summary>An entry of the console menu. Pages can link to the same view under the same name.</summary>
    public static ILocator MenuEntry(this IPage page, string name) => Navigation(page)
        .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = name, Exact = true });

    /// <summary>Opens a view from the console menu on a screen of any width.</summary>
    public static async Task OpenViewAsync(this IPage page, string name)
    {
        await ShowNavigationAsync(page);
        await page.MenuEntry(name).ClickAsync();
    }

    public static async Task SelectTenantAsync(this IPage page, string tenantId)
    {
        await OpenTenantMenuAsync(page);
        await TenantItem(page, tenantId).ClickAsync();
    }

    /// <summary>Waits until a tenant is the one of this browser tab.</summary>
    public static Task ExpectTenantAsync(this IPage page, string tenantId) => Assertions
        .Expect(page.GetByTestId("tenant-menu").First)
        .ToHaveAttributeAsync("data-tenant-id", tenantId);

    /// <summary>Waits until this browser tab has no usable tenant and asks for one.</summary>
    public static Task ExpectNoTenantAsync(this IPage page) => Assertions.Expect(
            page.GetByRole(
                AriaRole.Button,
                new PageGetByRoleOptions { Name = "Tenant: Select a tenant", Exact = true }))
        .ToBeVisibleAsync();

    /// <summary>Waits until the tenant menu offers this number of tenants, and closes the menu again.</summary>
    public static async Task ExpectTenantCountAsync(this IPage page, int count)
    {
        await OpenTenantMenuAsync(page);
        await Assertions.Expect(page.GetByRole(AriaRole.Menuitemradio)).ToHaveCountAsync(count);
        await page.Keyboard.PressAsync("Escape");
    }

    /// <summary>Waits until the tenant menu no longer offers a tenant, and closes the menu again.</summary>
    public static async Task ExpectTenantNotOfferedAsync(this IPage page, string tenantId)
    {
        await OpenTenantMenuAsync(page);
        await Assertions.Expect(page.GetByRole(AriaRole.Menuitemradio).First).ToBeVisibleAsync();
        await Assertions.Expect(TenantItem(page, tenantId)).ToHaveCountAsync(0);
        await page.Keyboard.PressAsync("Escape");
    }

    private static ILocator TenantItem(IPage page, string tenantId) =>
        page.Locator($"[role=menuitemradio][data-item-id='{tenantId}']");

    private static async Task OpenTenantMenuAsync(IPage page)
    {
        await ShowNavigationAsync(page);
        await page.Locator("[data-testid=tenant-menu]:visible [aria-haspopup=menu]").ClickAsync();
    }

    private static async Task ShowNavigationAsync(IPage page)
    {
        var button = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Menu", Exact = true });
        await Assertions.Expect(page.Locator(".app-shell")).ToBeVisibleAsync();
        if (await button.IsVisibleAsync())
            await button.ClickAsync();
    }
}
