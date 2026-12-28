// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Microsoft.Playwright;
using Pole.Testing;
using Xunit;
using Xunit.Sdk;

namespace Pole.Tests.E2E;

public sealed partial class GitOpsRepositoryFlowE2ETests
{
    private const string ConsoleAdoptedGroup = GitOpsConsoleFixtureNames.AdoptedGroup;
    private const string ConsoleAdoptedWeb = "console-adopted-web";
    private const string ConsoleAdoptedSecret = "console-adopted-secret";
    private const string ConsoleAdoptedBinding = "console-adopted-binding";

    [Fact]
    public async Task BrowserGitOpsLifecycleReviewsExactPlansAndRestoresManualControl()
    {
        using var caseTiming = _timings.Measure("e2e.case");
        using var setupTiming = _timings.Measure("e2e.setup");
        using var evidence = new TestPhaseJournal(
            nameof(BrowserGitOpsLifecycleReviewsExactPlansAndRestoresManualControl)).Activate();
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(18));
        var ct = budget.Token;
        fixture.EnableGitOpsNamespaceCleanup();
        var connection = await ConnectAsync(ct);
        const string profile = "console-adoption-profile";
        await CreateMixedCatalogAsync(ct, profile);
        var value = "console-value-" + Guid.NewGuid().ToString("N");
        var identities = await CreateConsoleManualInventoryAsync(profile, value, ct);
        var adoptedCommit = new string('b', 39) + "1";
        await PublishConsoleAsync(adoptedCommit, ConsoleAdoptionFiles(profile), ct);
        var source = await CreateConsoleSourceAsync(connection, ct);
        var blocked = await WaitAsync(source, item => item.GetProperty("status").GetString() == "Blocked", ct);
        await LifecycleActivityAsync(source, "pause", blocked, ct);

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
        var content = ConsoleContent(page);
        await OpenConsoleTaskAsync(page, source, "Adopt existing resources");
        var find = ConsoleButton(content, "Find");
        foreach (var (kind, name, id) in new[]
                 {
                     ("ResourceGroup", ConsoleAdoptedGroup, identities.Group),
                     ("WebService", ConsoleAdoptedWeb, identities.Web),
                     ("Secret", ConsoleAdoptedSecret, identities.Secret),
                 })
        {
            await ConsoleField(page, AriaRole.Combobox, "Kind").SelectOptionAsync(kind);
            await ConsoleField(page, AriaRole.Textbox, "Name").FillAsync(name);
            await find.ClickAsync();
            await ConsoleButton(content.GetByTestId($"gitops-candidate-{id}"), "Add").ClickAsync();
        }

        await ConsoleField(page, AriaRole.Combobox, "Kind").SelectOptionAsync("SecretBinding");
        await ConsoleField(page, AriaRole.Textbox, "Secret").FillAsync(ConsoleAdoptedSecret);
        await ConsoleField(page, AriaRole.Combobox, "Kind of its user").SelectOptionAsync("WebService");
        await ConsoleField(page, AriaRole.Textbox, "Name of its user").FillAsync(ConsoleAdoptedWeb);
        await ConsoleField(page, AriaRole.Textbox, "Name in Git").FillAsync("another-name");
        var candidates = await page.RunAndWaitForResponseAsync(
            () => find.ClickAsync(),
            response => response.Request.Method == "GET" &&
                new Uri(response.Url).AbsolutePath == $"{Root}/{source}/adoption-candidates" &&
                response.Url.Contains("relatedName=", StringComparison.Ordinal));
        Assert.Equal(200, candidates.Status);
        var bindingCandidate
            = Assert.Single((await candidates.JsonAsync())!.Value.GetProperty("items").EnumerateArray());
        Assert.Equal(ConsoleAdoptedBinding, bindingCandidate.GetProperty("name").GetString());
        Assert.Equal(identities.Binding, bindingCandidate.GetProperty("resourceId").GetString());
        AssertConsoleSafePayload(bindingCandidate, value);
        await ConsoleButton(content.GetByTestId($"gitops-candidate-{identities.Binding}"), "Add").ClickAsync();
        // The binding has a name already, so it is adopted under that one and not under the entered one.
        var adoptedResources = content.GetByRole(
            AriaRole.Region,
            new LocatorGetByRoleOptions { Name = "Resources to adopt", Exact = true });
        await Assertions.Expect(adoptedResources).ToContainTextAsync(ConsoleAdoptedBinding);
        await Assertions.Expect(adoptedResources).Not.ToContainTextAsync("another-name");
        var adoptedPreview = await BuildConsolePreviewAsync(page, source);
        AssertConsoleSafePayload(adoptedPreview, value);
        var adoptionActions = adoptedPreview.GetProperty("actions")
            .GetProperty("items")
            .EnumerateArray()
            .Where(item => item.GetProperty("action").GetString() == "Adopt")
            .ToArray();
        Assert.Equal(4, adoptionActions.Length);
        await ConfirmConsolePreviewAsync(page, source, adoptedPreview);
        JsonElement applied;
        try
        {
            applied = await LifecycleAppliedAsync(source, adoptedCommit, ct);
        }
        catch (XunitException)
        {
            var failed = await JsonAsync(HttpMethod.Get, $"{Root}/{source}", null, ct);
            var metadata = await fixture.WriteGitOpsLifecycleFailureMetadataAsync(source, LatestRunId(failed), ct);
            throw new XunitException("BrowserAdoptionLifecycleFailed; metadata=" + metadata);
        }

        Assert.Equal(4, applied.GetProperty("inventory").GetProperty("owned").GetInt64());
        var secret = await JsonAsync(HttpMethod.Get, "/api/v1/secrets/" + identities.Secret, null, ct);
        Assert.Equal(identities.SecretVersion, secret.GetProperty("currentVersion").GetInt64());
        AssertConsoleSafePayload(secret, value);
        await JsonAsync(HttpMethod.Get, "/api/v1/web-services/" + identities.Web, null, ct);

        // Confirmation authority expires on an owner fence change even if source/inventory metadata is unchanged.
        var removalCommit = new string('b', 39) + "2";
        await PublishConsoleAsync(removalCommit, ConsoleGroupFiles(ConsoleAdoptedGroup), ct);
        await OpenConsoleTaskAsync(page, source, "Apply the branch");
        var removeAbsent = content.Locator("input[type=radio][value=Remove]");
        await removeAbsent.CheckAsync();
        var stale = await BuildConsolePreviewAsync(page, source);
        var previewId = stale.GetProperty("id").GetString()!;
        await ConsoleButton(content, "Approve plan…").ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog);
        await Assertions.Expect(dialog).ToContainTextAsync("Data of these resources can be lost:");
        await Assertions.Expect(dialog).ToContainTextAsync(ConsoleAdoptedSecret);
        await Assertions.Expect(ConsoleButton(dialog, "Approve and run")).ToBeDisabledAsync();
        await dialog.GetByRole(AriaRole.Checkbox).CheckAsync();
        await fixture.AdvanceConsoleSecretReferenceFenceAsync(identities.Secret, ct);
        var rejected = await page.RunAndWaitForResponseAsync(
            () => ConsoleButton(dialog, "Approve and run").ClickAsync(),
            response => response.Request.Method == "POST" &&
                new Uri(response.Url).AbsolutePath == $"{Root}/{source}/previews/{previewId}/confirm");
        Assert.Equal(409, rejected.Status);
        await Assertions.Expect(dialog).ToHaveCountAsync(0);
        await Assertions.Expect(ConsoleButton(content, "Approve plan…")).ToHaveCountAsync(0);
        await content.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Make a new plan", Exact = true })
            .ClickAsync();
        await removeAbsent.CheckAsync();
        var removal = await BuildConsolePreviewAsync(page, source);
        Assert.NotEqual(previewId, removal.GetProperty("id").GetString());
        await ConfirmConsolePreviewAsync(page, source, removal, assertAcknowledgmentReset: true);
        var removed = await LifecycleAppliedAsync(source, removalCommit, ct);
        Assert.Equal(1, removed.GetProperty("inventory").GetProperty("owned").GetInt64());

        const string renamed = GitOpsConsoleFixtureNames.RenamedGroup;
        var renameCommit = new string('b', 39) + "3";
        await PublishConsoleAsync(renameCommit, ConsoleGroupFiles(renamed), ct);
        await OpenConsoleTaskAsync(page, source, "Rename or replace a resource");
        await ConsoleField(page, AriaRole.Combobox, "Resource")
            .First
            .SelectOptionAsync($"ResourceGroup/{identities.Group}");
        await ConsoleField(page, AriaRole.Textbox, $"Name in Git for {ConsoleAdoptedGroup}").FillAsync(renamed);
        var rename = await BuildConsolePreviewAsync(page, source);
        var replacement = Assert.Single(
            rename.GetProperty("actions").GetProperty("items").EnumerateArray(),
            action => action.GetProperty("action").GetString() == "Replace");
        var replacementId = replacement.GetProperty("replacement").GetProperty("resourceId").GetString()!;
        Assert.NotEqual(identities.Group, replacementId);
        await ConfirmConsolePreviewAsync(page, source, rename);
        await LifecycleAppliedAsync(source, renameCommit, ct);
        await ExpectLifecycleStatusAsync(
            HttpMethod.Get,
            "/api/v1/resource-groups/" + identities.Group,
            null,
            HttpStatusCode.NotFound,
            ct);

        var relocationCommit = new string('b', 39) + "4";
        await PublishConsoleAsync(
            relocationCommit,
            ConsoleGroupFiles(renamed).Concat(ConsoleGroupFiles(renamed, "moved")).ToArray(),
            ct);
        await OpenConsoleTaskAsync(page, source, "Move to another repository");
        await ConsoleField(page, AriaRole.Combobox, "GitHub connection").SelectOptionAsync(connection);
        await ConsoleField(page, AriaRole.Combobox, "Repository").SelectOptionAsync("9006");
        await ConsoleField(page, AriaRole.Combobox, "Branch").SelectOptionAsync("main");
        await ConsoleField(page, AriaRole.Textbox, "Directory").FillAsync("moved");
        var relocation = await BuildConsolePreviewAsync(page, source);
        Assert.Equal(
            "moved",
            relocation.GetProperty("input").GetProperty("repository").GetProperty("manifestDirectory").GetString());
        await ConfirmConsolePreviewAsync(page, source, relocation);
        var relocated = await LifecycleAppliedAsync(source, relocationCommit, ct);
        Assert.Equal("moved", relocated.GetProperty("repository").GetProperty("manifestDirectory").GetString());
        await OpenConsoleSourceAsync(page, source);

        // A source that still manages resources offers no deletion.
        var more = ConsoleButton(content, "More actions");
        if (await more.CountAsync() > 0)
            await more.ClickAsync();
        await Assertions.Expect(
                page.GetByRole(AriaRole.Menuitem, new PageGetByRoleOptions { Name = "Delete source", Exact = true }))
            .ToHaveCountAsync(0);
        await ExpectLifecycleStatusAsync(
            HttpMethod.Delete,
            $"{Root}/{source}?expectedRevision={relocated.GetProperty("revision").GetInt64()}",
            null,
            HttpStatusCode.Conflict,
            ct);

        using (var denied = await fixture.Stub.PostAsJsonAsync(
                   "/__e2e/gitops-console/access",
                   new { denied = true },
                   ct))
        {
            Assert.Equal(HttpStatusCode.NoContent, denied.StatusCode);
        }

        try
        {
            // Inventory-only detach remains available with the repository inaccessible.
            await OpenConsoleTaskAsync(page, source, "Detach from Git");
            await Assertions.Expect(content.GetByRole(AriaRole.Combobox)).ToHaveCountAsync(0);
            var detach = await BuildConsolePreviewAsync(page, source);
            Assert.Equal("Inventory", detach.GetProperty("input").GetProperty("kind").GetString());
            Assert.Equal(JsonValueKind.Null, detach.GetProperty("commit").ValueKind);
            await ConfirmConsolePreviewAsync(page, source, detach);
            var detached = await WaitAsync(source, item => item.GetProperty("activity").GetString() == "Detached", ct);
            Assert.Equal(0, detached.GetProperty("inventory").GetProperty("owned").GetInt64());
            await JsonAsync(
                HttpMethod.Put,
                "/api/v1/resource-groups/" + replacementId,
                new
                {
                    description = "Manual control restored through browser detach",
                    tags = new[] { "detached" },
                },
                ct);
            await OpenConsoleSourceAsync(page, source);
            await Assertions.Expect(ConsoleStatus(page)).ToHaveTextAsync("Detached");
            await ConsoleCommandAsync(page, source, "delete");
            await ExpectLifecycleStatusAsync(HttpMethod.Get, $"{Root}/{source}", null, HttpStatusCode.NotFound, ct);
        }
        finally
        {
            using var restored = await fixture.Stub.PostAsJsonAsync(
                "/__e2e/gitops-console/access",
                new { denied = false },
                ct);
            restored.EnsureSuccessStatusCode();
        }
    }

    /// <summary>Opens the form of a task from the plans of the source, with the inventory of now.</summary>
    private async Task OpenConsoleTaskAsync(
        IPage page,
        string source,
        string task)
    {
        await OpenConsoleSourceAsync(page, source, "plans");
        await ConsoleContent(page)
            .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = task, Exact = true })
            .ClickAsync();
    }

    private static async Task<JsonElement> BuildConsolePreviewAsync(IPage page, string source)
    {
        var plan = await ConsoleWriteAsync(
            page,
            ConsoleButton(ConsoleContent(page), "Show plan"),
            $"{Root}/{source}/previews");
        await Assertions.Expect(ConsoleButton(ConsoleContent(page), "Approve plan…")).ToBeVisibleAsync();
        Assert.EndsWith(
            $"/gitops/{source}/plans/{plan.GetProperty("id").GetString()}",
            page.Url,
            StringComparison.Ordinal);
        return plan;
    }

    private static async Task ConfirmConsolePreviewAsync(
        IPage page,
        string source,
        JsonElement preview,
        bool assertAcknowledgmentReset = false)
    {
        var id = preview.GetProperty("id").GetString()!;
        await ConsoleButton(ConsoleContent(page), "Approve plan…").ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog);
        var acknowledgment = dialog.GetByRole(AriaRole.Checkbox);
        if (await acknowledgment.CountAsync() > 0)
        {
            if (assertAcknowledgmentReset)
                await Assertions.Expect(acknowledgment).Not.ToBeCheckedAsync();

            await acknowledgment.CheckAsync();
        }
        else
        {
            Assert.False(assertAcknowledgmentReset, "Protected deletion must require a new acknowledgment.");
        }

        var response = await page.RunAndWaitForResponseAsync(
            () => ConsoleButton(dialog, "Approve and run").ClickAsync(),
            item => item.Request.Method == "POST" &&
                new Uri(item.Url).AbsolutePath == $"{Root}/{source}/previews/{id}/confirm");
        Assert.Equal(202, response.Status);
        var body = JsonSerializer.Deserialize<JsonElement>(response.Request.PostData!);
        Assert.Equal(["expectedRevision"], body.EnumerateObject().Select(property => property.Name));
        Assert.Equal(preview.GetProperty("revision").GetInt64(), body.GetProperty("expectedRevision").GetInt64());
        var run = (await response.JsonAsync())!.Value.GetProperty("runId").GetString();
        await page.WaitForURLAsync($"**/gitops/{source}/runs/{run}");
    }
}
