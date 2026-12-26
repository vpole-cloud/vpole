// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Microsoft.Playwright;
using Pole.Features.Core.Multitenancy;
using Pole.Testing;
using Pole.Tests.E2E.Infrastructure;
using Xunit;

namespace Pole.Tests.E2E;

public sealed partial class GitOpsRepositoryFlowE2ETests
{
    [Fact]
    public async Task BrowserGitOpsSourceRunsSettingsAndTenantAccess()
    {
        using var caseTiming = _timings.Measure("e2e.case");
        using var setupTiming = _timings.Measure("e2e.setup");
        using var evidence = new TestPhaseJournal(nameof(BrowserGitOpsSourceRunsSettingsAndTenantAccess)).Activate();
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var ct = budget.Token;
        var connection = await ConnectAsync(ct);
        const string name = "console-basic-group";
        var invalidCommit = new string('a', 39) + "1";
        var validCommit = new string('a', 39) + "2";
        var files = ConsoleGroupFiles(name);
        await PublishConsoleAsync(
            invalidCommit,
            files.Select(file => file with { Content = file.Content + "  unknownConsoleField: true\n" }).ToArray(),
            ct);

        string browserEndpoint;
        using (_timings.Measure("e2e.browser.acquire"))
        {
            browserEndpoint = await fixture.GetBrowserEndpointAsync(ct);
        }

        using var playwright = await Playwright.CreateAsync();
        var browser = await playwright.Chromium.ConnectAsync(
            browserEndpoint,
            new BrowserTypeConnectOptions { ExposeNetwork = "<loopback>" });
        setupTiming.Dispose();
        using var scenarioTiming = _timings.Measure("e2e.scenario");
        await using var browserDisposal = _timings.MeasureDisposal(browser, "e2e.browser.dispose");
        var context = await browser.NewContextAsync(
            new BrowserNewContextOptions
            {
                ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
                IgnoreHTTPSErrors = true,
            });
        await using var contextDisposal = _timings.MeasureDisposal(context, "e2e.browser.context.dispose");
        var page = await ConsoleLoginAsync(context, fixture.Alpha, fixture.Alpha.DefaultTenantId);
        await page.MenuEntry("GitOps").ClickAsync();
        var content = ConsoleContent(page);
        await content.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "New source", Exact = true })
            .ClickAsync();
        const string interval = "Check interval in seconds";
        await Assertions.Expect(ConsoleField(page, AriaRole.Spinbutton, interval)).ToHaveValueAsync("300");
        await Assertions.Expect(content.Locator("input[type=radio][value=Retain]")).ToBeCheckedAsync();
        await ConsoleField(page, AriaRole.Combobox, "GitHub connection").SelectOptionAsync(connection);
        await ConsoleField(page, AriaRole.Combobox, "Repository").SelectOptionAsync("9006");
        await ConsoleField(page, AriaRole.Combobox, "Branch").SelectOptionAsync("main");
        await ConsoleField(page, AriaRole.Textbox, "Directory").FillAsync("console");
        await ConsoleField(page, AriaRole.Spinbutton, interval).FillAsync("86400");
        var created = await ConsoleWriteAsync(page, ConsoleButton(content, "Create source"), Root);
        var source = created.GetProperty("id").GetString()!;
        await ExpectConsoleSourceAsync(page, source);
        var failed = await WaitAsync(source, item => item.GetProperty("status").GetString() == "Failed", ct);
        var originalRun = LatestRunId(failed);
        Assert.Equal(invalidCommit, failed.GetProperty("synchronization").GetProperty("observedCommit").GetString());
        await OpenConsoleSourceAsync(page, source);
        await Assertions.Expect(ConsoleStatus(page)).ToHaveTextAsync("Sync failed");

        // Retry retains the resolved input even after the branch has advanced; Sync reads its current head.
        await PublishConsoleAsync(validCommit, files, ct);
        await Assertions.Expect(ConsoleButton(content, "Retry this commit")).ToBeEnabledAsync();
        var retryResponse = await ConsoleCommandAsync(page, source, "retry");
        var retryBody = JsonSerializer.Deserialize<JsonElement>(retryResponse.Request.PostData!);
        Assert.Equal(originalRun, retryBody.GetProperty("runId").GetString());
        var retried = await WaitAsync(
            source,
            item => LatestRunId(item) != originalRun && item.GetProperty("status").GetString() == "Failed",
            ct);
        var retry = await JsonAsync(HttpMethod.Get, $"{Root}/{source}/runs/{LatestRunId(retried)}", null, ct);
        Assert.Equal(invalidCommit, retry.GetProperty("commit").GetString());
        Assert.Equal(originalRun, retry.GetProperty("retryOfRunId").GetString());
        await OpenConsoleSourceAsync(page, source);
        await ConsoleCommandAsync(page, source, "sync");
        var applied = await AppliedAsync(source, validCommit, ct);
        await OpenConsoleSourceAsync(page, source);
        await Assertions.Expect(ConsoleStatus(page)).ToHaveTextAsync("Synced");
        await content.GetByRole(
                AriaRole.Link,
                new LocatorGetByRoleOptions { Name = "GitOps sources", Exact = true })
            .ClickAsync();
        var row = content.GetByTestId($"resource-row-{source}");
        await Assertions.Expect(row).ToContainTextAsync("Synced");
        await Assertions.Expect(row).ToContainTextAsync("main · console");
        await Assertions.Expect(row).ToContainTextAsync("1 resource");
        await Assertions.Expect(row.Locator($"code[title='{validCommit}']")).ToBeVisibleAsync();
        var sourceLink = row.GetByRole(AriaRole.Link).First;
        Assert.Equal($"/gitops/{source}", await sourceLink.GetAttributeAsync("href"));
        await sourceLink.ClickAsync();
        await ExpectConsoleSourceAsync(page, source);
        var inventory = await JsonAsync(HttpMethod.Get, $"{Root}/{source}/resources?pageSize=50", null, ct);
        var resource = Assert.Single(inventory.GetProperty("items").EnumerateArray());
        var group = resource.GetProperty("resourceId").GetString()!;
        await ConsoleSectionAsync(page, "Resources");
        var managed = content.GetByTestId($"gitops-resource-{group}");
        await Assertions.Expect(managed).ToContainTextAsync("Declared in Git");
        await managed.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = name, Exact = true }).ClickAsync();
        await content.GetByRole(
                AriaRole.Link,
                new LocatorGetByRoleOptions { Name = "Open managing source", Exact = true })
            .ClickAsync();
        await ExpectConsoleSourceAsync(page, source);
        await ConsoleSectionAsync(page, "Runs");
        var run = LatestRunId(applied);
        await content.GetByTestId($"gitops-run-{run}").GetByRole(AriaRole.Link).First.ClickAsync();
        var runHeading = content.GetByRole(
            AriaRole.Heading,
            new LocatorGetByRoleOptions { Name = "Run of commit" });
        await Assertions.Expect(runHeading).ToBeVisibleAsync();
        Assert.EndsWith($"/gitops/{source}/runs/{run}", page.Url, StringComparison.Ordinal);
        await page.ReloadAsync();
        await Assertions.Expect(runHeading).ToBeVisibleAsync();

        await ConsoleSectionAsync(page, "Settings");
        var seconds = ConsoleField(page, AriaRole.Spinbutton, interval);
        await seconds.FillAsync("82000");
        var current = await JsonAsync(HttpMethod.Get, $"{Root}/{source}", null, ct);
        await JsonAsync(
            HttpMethod.Put,
            $"{Root}/{source}",
            new
            {
                expectedRevision = current.GetProperty("revision").GetInt64(),
                pollIntervalSeconds = 83000,
                prune = "Retain",
            },
            ct);
        // The page finds the newer settings with its next read and keeps the draft.
        var reapply = ConsoleButton(content, "Review and apply again");
        await Assertions.Expect(reapply)
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 60_000 });
        await Assertions.Expect(seconds).ToHaveValueAsync("82000");
        await Assertions.Expect(ConsoleButton(content, "Save changes")).ToBeDisabledAsync();
        await reapply.ClickAsync();
        var saved = await page.RunAndWaitForResponseAsync(
            () => ConsoleButton(content, "Save changes").ClickAsync(),
            response => response.Request.Method == "PUT" && new Uri(response.Url).AbsolutePath == Root + "/" + source);
        Assert.Equal(200, saved.Status);
        Assert.Equal(
            82000,
            JsonSerializer.Deserialize<JsonElement>(saved.Request.PostData!)
                .GetProperty("pollIntervalSeconds")
                .GetInt32());
        await Assertions.Expect(ConsoleButton(content, "Save changes")).ToBeDisabledAsync();
        await OpenConsoleSourceAsync(page, source, "settings");
        await Assertions.Expect(seconds).ToHaveValueAsync("82000");
        await Assertions.Expect(content.Locator("input[type=radio][value=Retain]")).ToBeCheckedAsync();
        await OpenConsoleSourceAsync(page, source);
        await ConsoleCommandAsync(page, source, "pause");
        await WaitAsync(source, item => item.GetProperty("activity").GetString() == "Paused", ct);
        await OpenConsoleSourceAsync(page, source);
        await Assertions.Expect(ConsoleStatus(page)).ToHaveTextAsync("Paused");
        await Assertions.Expect(ConsoleButton(content, "Sync now")).ToHaveCountAsync(0);
        await ConsoleCommandAsync(page, source, "resume");
        await WaitAsync(
            source,
            item => item.GetProperty("activity").GetString() == "Active" &&
                item.GetProperty("status").GetString() == "AlreadyCurrent",
            ct);
        await OpenConsoleSourceAsync(page, source);
        await ConsoleCommandAsync(page, source, "pause");

        var member = await fixture.InviteAndJoinAsync(
            fixture.Alpha.DefaultTenantId,
            fixture.Alpha,
            fixture.Beta,
            TenantRole.Viewer,
            ct);
        try
        {
            await using var viewerContext
                = await browser.NewContextAsync(new BrowserNewContextOptions { IgnoreHTTPSErrors = true });
            var viewer = await ConsoleLoginAsync(viewerContext, fixture.Beta, fixture.Alpha.DefaultTenantId);
            await OpenConsoleSourceAsync(viewer, source);
            await Assertions.Expect(ConsoleStatus(viewer)).ToHaveTextAsync("Paused");
            await Assertions.Expect(ConsoleButton(ConsoleContent(viewer), "Resume syncing")).ToHaveCountAsync(0);
            await viewer.GotoAsync(fixture.ConsoleUrl("gitops", source, "plans/new") + "?task=apply");
            await Assertions.Expect(ConsoleContent(viewer))
                .ToContainTextAsync("Your tenant access cannot plan changes.");
            await Assertions.Expect(ConsoleButton(ConsoleContent(viewer), "Show plan")).ToHaveCountAsync(0);
            await viewer.SelectTenantAsync(fixture.Beta.DefaultTenantId);
            await viewer.GotoAsync(fixture.ConsoleUrl("gitops", source));
            await Assertions.Expect(ConsoleContent(viewer)).ToContainTextAsync("This GitOps source was not found in");
            using var foreign = fixture.CreateAuthenticatedRequest(
                HttpMethod.Get,
                $"{Root}/{source}/resources",
                fixture.Beta,
                fixture.Beta.DefaultTenantId);
            using var response = await fixture.Api.SendAsync(foreign, ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        finally
        {
            using var request = fixture.CreateAuthenticatedRequest(
                HttpMethod.Delete,
                $"/api/v1/tenants/{fixture.Alpha.DefaultTenantId}/members/{member.GetProperty("id").GetString()}",
                fixture.Alpha,
                fixture.Alpha.DefaultTenantId);
            using var response = await fixture.Api.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
        }
    }
}
