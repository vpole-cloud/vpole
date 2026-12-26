// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Playwright;

namespace Pole.Tests.E2E.Infrastructure;

internal static class ConsoleSignIn
{
    /// <summary>
    /// Opens the console without a session, which leads to Keycloak, and signs in there. The browser then
    /// returns to the console by itself; the caller waits for what it needs next.
    /// </summary>
    public static async Task SignInAsync(
        this PoleE2EFixture fixture,
        IPage page,
        TestUser user,
        string path = "")
    {
        await page.GotoAsync(
            new Uri(fixture.FrontendBaseAddress, path).AbsoluteUri,
            new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.SubmitKeycloakLoginAsync(user.Email, user.Password);
    }

    /// <summary>Completes the Keycloak login form that the browser shows or is about to show.</summary>
    public static async Task SubmitKeycloakLoginAsync(
        this IPage page,
        string email,
        string password)
    {
        await page.GetByLabel("Username or email").FillAsync(email);
        await page.GetByRole(AriaRole.Textbox, new PageGetByRoleOptions { Name = "Password", Exact = true })
            .FillAsync(password);
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Sign In", Exact = true }).ClickAsync();
    }
}
