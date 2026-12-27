// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Pole.Tests.E2E.Infrastructure;

/// <summary>The page of one web service: its sections, its actions and its list of deployments.</summary>
internal static class WebServicePages
{
    /// <summary>The link of a section. With a draft inside, its name also says that changes are not saved.</summary>
    public static ILocator ServiceSection(this IPage page, string name) => page.GetByTestId("section-links")
        .GetByRole(
            AriaRole.Link,
            new LocatorGetByRoleOptions { NameRegex = new Regex($"^{Regex.Escape(name)}( ?, unsaved changes)?$") });

    public static async Task OpenServiceSectionAsync(this IPage page, string name)
    {
        await page.ServiceSection(name).ClickAsync();
        await page.ExpectServiceSectionAsync(name);
    }

    public static Task ExpectServiceSectionAsync(this IPage page, string name) => Assertions
        .Expect(page.ServiceSection(name))
        .ToHaveAttributeAsync("aria-current", "page");

    /// <summary>Waits until the link of a section says that the section holds unsaved changes.</summary>
    public static Task ExpectServiceDraftAsync(this IPage page, string name) => Assertions
        .Expect(page.ServiceSection(name))
        .ToContainTextAsync("unsaved changes");

    /// <summary>Waits until a section holds nothing unsaved: a deployment asks about unsaved changes first.</summary>
    public static Task ExpectNoServiceDraftAsync(this IPage page, string name) => Assertions
        .Expect(page.ServiceSection(name))
        .Not
        .ToContainTextAsync("unsaved changes");

    /// <summary>Fills the page of a new service that runs an image; every other setting keeps its default.</summary>
    public static async Task FillServiceFromImageAsync(
        this IPage page,
        string name,
        string resourceGroupId)
    {
        await page.GetByLabel("Registry").FillAsync("docker.io");
        await page.GetByLabel("Image", new PageGetByLabelOptions { Exact = true })
            .FillAsync("nginxinc/nginx-unprivileged");
        await page.GetByLabel("Tag", new PageGetByLabelOptions { Exact = true }).FillAsync("1.27.5-alpine");
        await page.GetByLabel("Name", new PageGetByLabelOptions { Exact = true }).FillAsync(name);
        await page.GetByRole(AriaRole.Combobox, new PageGetByRoleOptions { Name = "Resource group" })
            .SelectOptionAsync(resourceGroupId);
        await page.GetByLabel("Application port").FillAsync("8080");
        await page.OpenMoreSettingsAsync();
        await Assertions.Expect(page.GetByLabel("Path", new PageGetByLabelOptions { Exact = true }))
            .ToHaveValueAsync("/");
        await Assertions.Expect(page.GetByLabel("Port", new PageGetByLabelOptions { Exact = true }))
            .ToHaveValueAsync("8080");
        // The scopes of the group are read when the group is chosen, and its default one is selected.
        await Assertions.Expect(
                page.GetByRole(AriaRole.Combobox, new PageGetByRoleOptions { Name = "Isolation scope" })
                    .Locator("option:checked"))
            .ToHaveTextAsync("default (default)");
    }

    public static async Task OpenMoreSettingsAsync(this IPage page)
    {
        var more = page.Locator("details", new PageLocatorOptions { HasText = "More settings" });
        if (await more.GetAttributeAsync("open") is null)
            await more.Locator("summary").ClickAsync();
    }

    /// <summary>The value of a variable on the Configuration page.</summary>
    public static ILocator ServiceVariable(this IPage page, string name) => page.GetByLabel(
        $"Value of {name}",
        new PageGetByLabelOptions { Exact = true });

    /// <summary>Adds a variable to the draft of the Configuration page.</summary>
    public static async Task AddServiceVariableAsync(
        this IPage page,
        string name,
        string value)
    {
        await page.AddServiceVariableButton().ClickAsync();
        await page.GetByLabel("Name of the new variable", new PageGetByLabelOptions { Exact = true }).FillAsync(name);
        await page.ServiceVariable(name).FillAsync(value);
    }

    public static ILocator AddServiceVariableButton(this IPage page) => page.GetByRole(
        AriaRole.Button,
        new PageGetByRoleOptions { Name = "Add variable", Exact = true });

    /// <summary>The button of the save bar, which is there only while the settings have changes.</summary>
    public static ILocator SaveServiceButton(this IPage page) => page.GetByRole(
        AriaRole.Button,
        new PageGetByRoleOptions { Name = "Save and roll out", Exact = true });

    /// <summary>The link to a service in the open list. Its group can have the same name, so the row decides.</summary>
    public static ILocator ServiceLink(this IPage page, string id) =>
        page.GetByTestId($"resource-row-{id}").GetByRole(AriaRole.Link).First;

    /// <summary>Goes from the page of a service to the list, as its breadcrumb offers.</summary>
    public static Task OpenServiceListAsync(this IPage page) => page
        .GetByRole(AriaRole.Navigation, new PageGetByRoleOptions { Name = "Breadcrumb", Exact = true })
        .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Web services", Exact = true })
        .ClickAsync();

    public static ILocator ServiceActions(this IPage page) => page.Locator("#app-content")
        .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "More actions", Exact = true });

    public static async Task ChooseServiceActionAsync(this IPage page, string name)
    {
        await page.ServiceActions().ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new PageGetByRoleOptions { Name = name, Exact = true }).ClickAsync();
    }

    /// <summary>The entry of a release in the open list of deployments.</summary>
    public static ILocator Release(this IPage page, long revision) => page.Locator("[data-testid^='change-']")
        .Filter(
            new LocatorFilterOptions
            {
                HasTextRegex = new Regex(string.Create(CultureInfo.InvariantCulture, $"Release {revision},")),
            });

    /// <summary>Waits until the open list of deployments has this release on top.</summary>
    public static Task ExpectNewestReleaseAsync(
        this IPage page,
        long revision,
        float timeout = 10_000) => Assertions.Expect(page.Locator("[data-testid^='change-']").First)
        .ToContainTextAsync(
            string.Create(CultureInfo.InvariantCulture, $"Release {revision},"),
            new LocatorAssertionsToContainTextOptions { Timeout = timeout });
}
