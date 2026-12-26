// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Microsoft.Playwright;
using Pole.Testing;
using Pole.Tests.E2E.Infrastructure;
using Xunit;

namespace Pole.Tests.E2E;

public sealed partial class GitOpsRepositoryFlowE2ETests
{
    private static ILocator ConsoleContent(IPage page) => page.Locator("#app-content");

    private static ILocator ConsoleStatus(IPage page) => page.GetByTestId("source-status");

    private static async Task ExpectConsoleSourceAsync(IPage page, string source)
    {
        await Assertions.Expect(ConsoleStatus(page)).ToBeVisibleAsync();
        Assert.Equal(source, ConsoleAddress.Page(page.Url));
    }

    private static ILocator ConsoleButton(ILocator owner, string name) => owner.GetByRole(
        AriaRole.Button,
        new LocatorGetByRoleOptions { Name = name, Exact = true });

    private static ILocator ConsoleField(
        IPage page,
        AriaRole role,
        string label) => ConsoleContent(page)
        .GetByRole(role, new LocatorGetByRoleOptions { Name = label, Exact = true });

    private static Task ConsoleSectionAsync(IPage page, string section) => page.GetByTestId("section-links")
        .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = section, Exact = true })
        .ClickAsync();

    private async Task<IPage> ConsoleLoginAsync(
        IBrowserContext context,
        TestUser user,
        string tenant)
    {
        var page = await BrowserEvidence.NewPageAsync(context);
        await fixture.SignInAsync(page, user);
        await page.SelectTenantAsync(tenant);
        return page;
    }

    /// <summary>Loads a source again, so the page shows what the API returns now.</summary>
    private async Task OpenConsoleSourceAsync(
        IPage page,
        string source,
        string? section = null)
    {
        await page.GotoAsync(fixture.ConsoleUrl("gitops", source, section));
        await ExpectConsoleSourceAsync(page, source);
    }

    private static async Task<IResponse> ConsoleCommandAsync(
        IPage page,
        string source,
        string action)
    {
        var (label, confirm) = action switch
        {
            "sync" => ("Sync now", "Sync now"),
            "retry" => ("Retry this commit", "Retry"),
            "pause" => ("Pause syncing", "Pause"),
            "resume" => ("Resume syncing", "Resume"),
            "delete" => ("Delete source", "Delete source"),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
        };
        if (action is "pause" or "delete")
        {
            await ConsoleButton(ConsoleContent(page), "More actions").ClickAsync();
            await page.GetByRole(AriaRole.Menuitem, new PageGetByRoleOptions { Name = label, Exact = true })
                .ClickAsync();
        }
        else
            await ConsoleButton(ConsoleContent(page), label).ClickAsync();

        var dialog = page.GetByRole(AriaRole.Dialog);
        var response = await page.RunAndWaitForResponseAsync(
            () => ConsoleButton(dialog, confirm).ClickAsync(),
            item => item.Request.Method == (action == "delete" ? "DELETE" : "POST") &&
                new Uri(item.Url).AbsolutePath.TrimEnd('/') ==
                Root + "/" + source + (action == "delete" ? "" : "/" + action));
        Assert.Contains(response.Status, new[] { 200, 202, 204 });
        return response;
    }

    private async Task PublishConsoleAsync(
        string commit,
        IReadOnlyList<RepositoryExampleFile> files,
        CancellationToken ct)
    {
        using var response = await fixture.Stub.PostAsJsonAsync("/__e2e/gitops-console", new { commit, files }, ct);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private async Task<string> CreateConsoleSourceAsync(string connection, CancellationToken ct)
    {
        var created = await JsonAsync(
            HttpMethod.Post,
            Root,
            new
            {
                idempotencyKey = Guid.NewGuid(),
                provider = "GitHub",
                connectionId = connection,
                externalRepositoryId = "9006",
                branch = "main",
                manifestDirectory = "console",
                pollIntervalSeconds = 86400,
                prune = "Retain",
            },
            ct);
        return created.GetProperty("id").GetString()!;
    }

    private static IReadOnlyList<RepositoryExampleFile> ConsoleGroupFiles(string name, string directory = "console") =>
        RepositoryExampleFiles.Read("src/features/GitOps/examples/minimal/manifests", directory)
            .Where(file => file.Path.EndsWith("/resource-group.yaml", StringComparison.Ordinal))
            .Select(file => file with
            {
                Content = file.Content.Replace("gitops-minimal-group", name, StringComparison.Ordinal),
            })
            .ToArray();

    private static async Task<JsonElement> ConsoleWriteAsync(
        IPage page,
        ILocator button,
        string path)
    {
        var response = await page.RunAndWaitForResponseAsync(
            () => button.ClickAsync(),
            item => item.Request.Method == "POST" && new Uri(item.Url).AbsolutePath.TrimEnd('/') == path);
        Assert.Contains(response.Status, new[] { 200, 201, 202 });
        var headers = await response.Request.AllHeadersAsync();
        Assert.True(
            headers.TryGetValue("authorization", out var authorization) &&
            authorization.StartsWith("Bearer ", StringComparison.Ordinal),
            "Browser writes require real authentication.");
        Assert.True(headers.ContainsKey("x-pole-tenant-id"), "Every browser write must carry its active tenant.");
        return (await response.JsonAsync())!.Value;
    }

    private static void AssertConsoleSafePayload(JsonElement payload, string forbidden)
    {
        var serialized = payload.GetRawText();
        Assert.False(
            serialized.Contains(forbidden, StringComparison.Ordinal),
            "GitOps metadata must exclude secret plaintext.");
        foreach (var field in new[] { "rawYaml", "acceptedSpec", "dockerfile", "credentials", "plaintext" })
            Assert.DoesNotContain('"' + field + '"', serialized, StringComparison.OrdinalIgnoreCase);
    }
}
