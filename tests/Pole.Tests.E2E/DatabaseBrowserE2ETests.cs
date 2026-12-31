// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Pole.Testing;
using Pole.Tests.E2E.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Pole.Tests.E2E;

[Collection(PoleE2ECollection.Name)]
public sealed partial class DatabaseBrowserE2ETests(
    PoleE2EFixture fixture,
    ITestOutputHelper output
)
{
    private readonly TestTimings _timings = new(typeof(DatabaseBrowserE2ETests));

    [Fact]
    public async Task User_can_provision_and_edit_PostgreSQL_with_transient_credentials_and_readable_placement()
    {
        using var caseTiming = _timings.Measure("e2e.case");
        using var setupTiming = _timings.Measure("e2e.setup");
        using var testEvidence = new TestPhaseJournal(
                nameof(User_can_provision_and_edit_PostgreSQL_with_transient_credentials_and_readable_placement))
            .Activate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var resources = new TestResourceScope("PostgreSQL browser E2E", timings: _timings);
        await resources.RunAsync(async () =>
        {
            var name = $"pg-{Guid.NewGuid():N}"[..16];
            var group = await CreateGroupAsync(name, timeout.Token);
            resources.Defer("delete PostgreSQL browser group", token => DeleteGroupAsync(group, token));
            var placement = await PrepareStorageProfileAsync("pole/postgresql", timeout.Token);
            resources.Defer(
                "disable database storage profile",
                token => PlatformTestProfiles.DisableStorageAsync(fixture, placement.ProfileId, token));
            var profile = await CreateComputeProfileAsync(placement.TargetId, timeout.Token);
            var profileId = profile.GetProperty("id").GetString()!;
            resources.Defer(
                "delete database compute profile",
                token => DeleteComputeProfileAsync(profileId, profile.GetProperty("revision").GetInt64(), token));
            string browserEndpoint;
            using (_timings.Measure("e2e.browser.acquire"))
            {
                browserEndpoint = await fixture.GetBrowserEndpointAsync(timeout.Token);
            }

            using var playwright = await Playwright.CreateAsync();
            var browser = await playwright.Chromium.ConnectAsync(
                browserEndpoint,
                new BrowserTypeConnectOptions { ExposeNetwork = "<loopback>" });
            await using var browserDisposal = _timings.MeasureDisposal(browser, "e2e.browser.dispose");
            setupTiming.Dispose();
            using var scenarioTiming = _timings.Measure("e2e.scenario");
            var context = await browser.NewContextAsync(
                new BrowserNewContextOptions
                {
                    ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
                    IgnoreHTTPSErrors = true,
                });
            await using var contextDisposal = _timings.MeasureDisposal(context, "e2e.browser.context.dispose");
            var page = await BrowserEvidence.NewPageAsync(context);
            await LoginAsync(page);
            var content = page.Locator("#app-content");
            await page.MenuEntry("PostgreSQL").ClickAsync();
            await content.GetByRole(
                    AriaRole.Heading,
                    new LocatorGetByRoleOptions { Name = "PostgreSQL databases", Exact = true })
                .WaitForAsync();
            await BrowserWorkspaceReadiness.AssertAsync(page, ConsoleAddress.List, "PostgreSQL databases");
            // An empty list repeats the link of its heading.
            await content.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "New database", Exact = true })
                .First
                .ClickAsync();
            await content.GetByLabel("Resource group").SelectOptionAsync(group);
            await OpenMoreSettingsAsync(content, timeout.Token);
            await content.GetByLabel("Storage profile").SelectOptionAsync(placement.ProfileId);
            var create = content.GetByRole(
                AriaRole.Button,
                new LocatorGetByRoleOptions { Name = "Create database", Exact = true });
            try
            {
                await Assertions.Expect(create)
                    .ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 20_000 });
            }
            catch
            {
                // The form contains metadata only: the password is generated when the form is sent.
                await BrowserWorkspaceReadiness.AssertAsync(page, ConsoleAddress.New, "New database");
                output.WriteLine("Creation form prerequisite messages: " + await content.InnerTextAsync());
                throw;
            }

            Assert.True(
                await content.GetByLabel("Instances", new LocatorGetByLabelOptions { Exact = true }).IsEnabledAsync());
            await content.GetByLabel("Name", new LocatorGetByLabelOptions { Exact = true }).FillAsync(name);
            await BrowserWorkspaceReadiness.AssertAsync(page, ConsoleAddress.New, "New database");
            await content.GetByLabel("Storage per instance (GiB)", new LocatorGetByLabelOptions { Exact = true })
                .FillAsync("1");
            var accepted = await page.RunAndWaitForResponseAsync(
                () => create.ClickAsync(),
                response => response.Request.Method == "POST" &&
                    new Uri(response.Url).AbsolutePath.TrimEnd('/') == "/api/v1/postgres");
            Assert.Equal(202, accepted.Status);
            var created = await accepted.JsonAsync() ??
                throw new InvalidOperationException("PostgreSQL create response is missing.");
            var id = created.GetProperty("id").GetString()!;
            resources.Defer("delete browser PostgreSQL", token => DeleteDatabaseAsync("postgres", id, name, token));
            await fixture.WaitForNamespaceCreationAsync(group, timeout.Token);
            await content.GetByRole(AriaRole.Heading, new LocatorGetByRoleOptions { Name = name, Exact = true })
                .WaitForAsync();
            await BrowserWorkspaceReadiness.AssertAsync(page, id, name);
            await WaitForAppliedAsync("postgres", id, timeout.Token);
            // The page reads the result by itself, and only then offers the generated password.
            await content.GetByRole(
                    AriaRole.Button,
                    new LocatorGetByRoleOptions { Name = "Show credentials", Exact = true })
                .ClickAsync();
            var hide = content.GetByRole(
                AriaRole.Button,
                new LocatorGetByRoleOptions { Name = "Hide credentials", Exact = true });
            await Assertions.Expect(
                    content.GetByRole(
                        AriaRole.Button,
                        new LocatorGetByRoleOptions { Name = "Copy password", Exact = true }))
                .ToBeVisibleAsync();
            await hide.ClickAsync();
            await content.GetByText("Deployment details", new LocatorGetByTextOptions { Exact = true }).ClickAsync();
            await Assertions.Expect(content.GetByText("postgresql · TCP", new LocatorGetByTextOptions { Exact = true }))
                .ToBeVisibleAsync();
            await BrowserWorkspaceReadiness.AssertAsync(page, id, name);
            await page.GetByTestId("section-links")
                .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Configuration" })
                .ClickAsync();
            Assert.True(
                await content.GetByLabel("Storage per instance (GiB)", new LocatorGetByLabelOptions { Exact = true })
                    .IsEnabledAsync());
            var compute = content.GetByLabel("Compute profile");
            // Select our known non-default profile rather than relying on option order.
            using (var currentRead = fixture.CreateAuthenticatedRequest(
                       HttpMethod.Get,
                       $"/api/v1/postgres/{id}",
                       fixture.Alpha,
                       fixture.Alpha.DefaultTenantId))
            using (var currentResponse = await fixture.Api.SendAsync(currentRead, timeout.Token))
            {
                currentResponse.EnsureSuccessStatusCode();
                var currentDatabase = await currentResponse.Content.ReadFromJsonAsync<JsonElement>(timeout.Token);
                Assert.NotEqual(
                    profileId,
                    currentDatabase.GetProperty("placement")
                        .GetProperty("compute")
                        .GetProperty("profile")
                        .GetProperty("computeProfileId")
                        .GetString());
            }

            await Assertions.Expect(compute.Locator($"option[value='{profileId}']")).ToHaveCountAsync(1);
            await compute.SelectOptionAsync(profileId);
            await page.GetByTestId("section-links")
                .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Overview" })
                .ClickAsync();
            await page.GetByTestId("section-links")
                .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Configuration" })
                .ClickAsync();
            Assert.Equal(profileId, await compute.InputValueAsync());
            await BrowserWorkspaceReadiness.AssertAsync(page, id, "Database configuration");
            var updated = await page.RunAndWaitForResponseAsync(
                () => content.GetByRole(
                        AriaRole.Button,
                        new LocatorGetByRoleOptions { Name = "Save changes", Exact = true })
                    .ClickAsync(),
                response => response.Request.Method == "PUT" &&
                    new Uri(response.Url).AbsolutePath.EndsWith($"/postgres/{name}", StringComparison.Ordinal));
            Assert.Equal(202, updated.Status);
            using (var read = fixture.CreateAuthenticatedRequest(
                       HttpMethod.Get,
                       $"/api/v1/postgres/{id}",
                       fixture.Alpha,
                       fixture.Alpha.DefaultTenantId))
            using (var persisted = await fixture.Api.SendAsync(read, timeout.Token))
            {
                persisted.EnsureSuccessStatusCode();
                var database = await persisted.Content.ReadFromJsonAsync<JsonElement>(timeout.Token);
                Assert.Equal(
                    profileId,
                    database.GetProperty("placement")
                        .GetProperty("compute")
                        .GetProperty("profile")
                        .GetProperty("computeProfileId")
                        .GetString());
                Assert.Equal(1, database.GetProperty("spec").GetProperty("instances").GetInt32());
                Assert.Equal(1, database.GetProperty("spec").GetProperty("storage").GetInt32());
            }

            await page.ReloadAsync();
            await content.GetByRole(
                    AriaRole.Heading,
                    new LocatorGetByRoleOptions { Name = "Database configuration", Exact = true })
                .WaitForAsync();
            Assert.Equal(
                "1",
                await content.GetByLabel("Storage per instance (GiB)", new LocatorGetByLabelOptions { Exact = true })
                    .InputValueAsync());
            await WaitForAppliedAsync("postgres", id, timeout.Token);
            await page.GetByTestId("section-links")
                .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Credentials" })
                .ClickAsync();
            await BrowserWorkspaceReadiness.AssertAsync(page, id, name);
            // The owner can rotate the administrator credential.
            Assert.Equal(1, await content.Locator("input[type=password]:visible").CountAsync());
            await page.GetByTestId("section-links")
                .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Overview" })
                .ClickAsync();
        });
    }

    /// <summary>
    ///     Opens the settings that have defaults. The form opens them by itself when a default is missing, so a
    ///     click can meet that and close them again.
    /// </summary>
    private static async Task OpenMoreSettingsAsync(ILocator content, CancellationToken cancellationToken)
    {
        while (!await content.GetByLabel("Storage profile").IsVisibleAsync())
        {
            await content.GetByText("More settings", new LocatorGetByTextOptions { Exact = true }).ClickAsync();
            await Task.Delay(250, cancellationToken);
        }
    }

    [Fact]
    public async Task User_can_provision_edit_and_delete_Redis_with_readable_single_target_placement()
    {
        using var caseTiming = _timings.Measure("e2e.case");
        using var setupTiming = _timings.Measure("e2e.setup");
        using var testEvidence = new TestPhaseJournal(
            nameof(User_can_provision_edit_and_delete_Redis_with_readable_single_target_placement)).Activate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var resources = new TestResourceScope("Redis browser E2E", TimeSpan.FromMinutes(5), _timings);
        await resources.RunAsync(async () =>
        {
            var name = $"redis-{Guid.NewGuid():N}"[..18];
            var group = await CreateGroupAsync(name, timeout.Token);
            resources.Defer("delete Redis browser group", token => DeleteGroupAsync(group, token));
            var placement = await PrepareStorageProfileAsync("pole/redis", timeout.Token);
            resources.Defer(
                "disable database storage profile",
                token => PlatformTestProfiles.DisableStorageAsync(fixture, placement.ProfileId, token));
            string browserEndpoint;
            using (_timings.Measure("e2e.browser.acquire"))
            {
                browserEndpoint = await fixture.GetBrowserEndpointAsync(timeout.Token);
            }

            using var playwright = await Playwright.CreateAsync();
            var browser = await playwright.Chromium.ConnectAsync(
                browserEndpoint,
                new BrowserTypeConnectOptions { ExposeNetwork = "<loopback>" });
            await using var browserDisposal = _timings.MeasureDisposal(browser, "e2e.browser.dispose");
            setupTiming.Dispose();
            using var scenarioTiming = _timings.Measure("e2e.scenario");
            var context = await browser.NewContextAsync(
                new BrowserNewContextOptions
                {
                    ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
                    IgnoreHTTPSErrors = true,
                });
            await using var contextDisposal = _timings.MeasureDisposal(context, "e2e.browser.context.dispose");
            var page = await BrowserEvidence.NewPageAsync(context);
            await LoginAsync(page);
            var content = page.Locator("#app-content");
            await page.MenuEntry("Redis").ClickAsync();
            await content.GetByRole(
                    AriaRole.Heading,
                    new LocatorGetByRoleOptions { Name = "Redis services", Exact = true })
                .WaitForAsync();
            await BrowserWorkspaceReadiness.AssertAsync(page, ConsoleAddress.List, "Redis services");
            // An empty list repeats the link of its heading.
            await content.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "New Redis", Exact = true })
                .First
                .ClickAsync();
            await content.GetByLabel("Resource group").SelectOptionAsync(group);
            await OpenMoreSettingsAsync(content, timeout.Token);
            await content.GetByLabel("Storage profile").SelectOptionAsync(placement.ProfileId);
            await content.GetByLabel("Name", new LocatorGetByLabelOptions { Exact = true }).FillAsync(name);
            await content.GetByLabel("Tags").FillAsync("e2e, cache");
            var create = content.GetByRole(
                AriaRole.Button,
                new LocatorGetByRoleOptions { Name = "Create Redis", Exact = true });
            await Assertions.Expect(create)
                .ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 20_000 });
            await BrowserWorkspaceReadiness.AssertAsync(page, ConsoleAddress.New, "New Redis service");
            var accepted = await page.RunAndWaitForResponseAsync(
                () => create.ClickAsync(),
                response => response.Request.Method == "POST" &&
                    new Uri(response.Url).AbsolutePath.TrimEnd('/') == "/api/v1/redis-services");
            Assert.Equal(202, accepted.Status);
            var created = await accepted.JsonAsync() ??
                throw new InvalidOperationException("Redis response is missing.");
            var id = created.GetProperty("redisId").GetString()!;
            resources.Defer("delete browser Redis", token => DeleteDatabaseAsync("redis-services", id, name, token));
            await fixture.WaitForNamespaceCreationAsync(group, timeout.Token);
            await WaitForAppliedAsync("redis-services", id, timeout.Token);
            await content.GetByRole(AriaRole.Heading, new LocatorGetByRoleOptions { Name = name, Exact = true })
                .WaitForAsync();
            await content.GetByText("Deployment details", new LocatorGetByTextOptions { Exact = true }).ClickAsync();
            await Assertions.Expect(content.GetByText("redis · TCP", new LocatorGetByTextOptions { Exact = true }))
                .ToBeVisibleAsync();
            await BrowserWorkspaceReadiness.AssertAsync(page, id, name);
            await page.GetByTestId("section-links")
                .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Configuration" })
                .ClickAsync();
            // The section "Tags" has the name of its field.
            var tags = content.GetByRole(AriaRole.Textbox, new LocatorGetByRoleOptions { Name = "Tags", Exact = true });
            await tags.FillAsync("e2e, updated");
            await page.GetByTestId("section-links")
                .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Overview" })
                .ClickAsync();
            await page.GetByTestId("section-links")
                .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Configuration" })
                .ClickAsync();
            Assert.Contains("updated", await tags.InputValueAsync());
            await BrowserWorkspaceReadiness.AssertAsync(page, id, name);
            var updated = await page.RunAndWaitForResponseAsync(
                () => content.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save", Exact = true })
                    .ClickAsync(),
                response => response.Request.Method == "PUT" && new Uri(response.Url).AbsolutePath.EndsWith(
                    $"/redis-services/{name}",
                    StringComparison.Ordinal));
            Assert.Equal(202, updated.Status);
            await page.ReloadAsync();
            // The server keeps tags as a set, and their order differs between two of its processes.
            await Assertions.Expect(tags).ToHaveValueAsync(new Regex("^(e2e, updated|updated, e2e)$"));
            await Assertions.Expect(content.GetByText("1 GiB", new LocatorGetByTextOptions { Exact = true }))
                .ToBeVisibleAsync();
            await WaitForAppliedAsync("redis-services", id, timeout.Token);
            await content.GetByRole(
                    AriaRole.Button,
                    new LocatorGetByRoleOptions { Name = "More actions", Exact = true })
                .ClickAsync();
            await page.GetByRole(AriaRole.Menuitem, new PageGetByRoleOptions { Name = "Delete Redis", Exact = true })
                .ClickAsync();
            var deleted = await page.RunAndWaitForResponseAsync(
                () => page.GetByRole(AriaRole.Dialog)
                    .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Delete Redis", Exact = true })
                    .ClickAsync(),
                response => response.Request.Method == "DELETE" && new Uri(response.Url).AbsolutePath.EndsWith(
                    $"/redis-services/{name}",
                    StringComparison.Ordinal));
            Assert.Equal(202, deleted.Status);
        });
    }

    private async Task LoginAsync(IPage page)
    {
        await fixture.SignInAsync(page, fixture.Alpha);
        await page.SelectTenantAsync(fixture.Alpha.DefaultTenantId);
    }

    private async Task<string> CreateGroupAsync(string name, CancellationToken token)
    {
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Post,
            "/api/v1/resource-groups",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        request.Content
            = JsonContent.Create(new { name, description = "Database browser test", tags = new[] { "e2e" } });
        using var response = await fixture.Api.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        return result.GetProperty("id").GetString()!;
    }

    private async Task<(string TargetId, string ProfileId, string ProfileName)> PrepareStorageProfileAsync(
        string resourceType,
        CancellationToken token)
    {
        using var targetsRequest = fixture.CreatePlatformAdminRequest(
            HttpMethod.Get,
            "/api/v1/platform/deployment-targets/");
        using var targetsResponse = await fixture.Api.SendAsync(targetsRequest, token);
        targetsResponse.EnsureSuccessStatusCode();
        var targets = await targetsResponse.Content.ReadFromJsonAsync<JsonElement>(token);
        var targetId = targets.EnumerateArray()
            .Single(target => target.GetProperty("isDefault").GetBoolean())
            .GetProperty("id")
            .GetString()!;
        using var classesRequest = fixture.CreatePlatformAdminRequest(
            HttpMethod.Get,
            $"/api/v1/platform/storage/storage-classes?deploymentTargetId={targetId}");
        using var classesResponse = await fixture.Api.SendAsync(classesRequest, token);
        classesResponse.EnsureSuccessStatusCode();
        var classes = await classesResponse.Content.ReadFromJsonAsync<JsonElement>(token);
        var storageClassName = classes.EnumerateArray().First().GetProperty("name").GetString()!;
        using var request = fixture.CreatePlatformAdminRequest(HttpMethod.Post, "/api/v1/platform/storage/profiles");
        request.Content = JsonContent.Create(
            new
            {
                technicalName = $"disk-{Guid.NewGuid():N}",
                displayName = $"Browser test disk {resourceType}",
                description = "Ephemeral test profile",
                mediaType = "Network",
                performanceTier = "Standard",
                isEnabled = true,
                isDefault = false,
                targetMappings = new[] { new { deploymentTargetId = targetId, storageClassName } },
                allowedResourceTypes = new[] { resourceType },
                tenantAccess = new { mode = "SelectedTenants", tenantIds = new[] { fixture.Alpha.DefaultTenantId } },
            });
        using var response = await fixture.Api.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        var profile = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        return (targetId, profile.GetProperty("id").GetString()!, profile.GetProperty("technicalName").GetString()!);
    }

    private async Task<JsonElement> CreateComputeProfileAsync(string targetId, CancellationToken ct)
    {
        using var request = fixture.CreatePlatformAdminRequest(HttpMethod.Post, "/api/v1/platform/compute-profiles/");
        request.Content = JsonContent.Create(
            new
            {
                technicalName = $"database-edit-{Guid.NewGuid():N}",
                displayName = $"Database edit {Guid.NewGuid():N}",
                description = "Owned browser configuration test profile",
                resources = new
                {
                    requests = new { cpuMillis = 50, memoryMi = 128 }, limits = new { cpuMillis = 250, memoryMi = 256 },
                },
                architecture = "Any",
                extendedResources = Array.Empty<object>(),
                allowedResourceTypes = new[] { "pole/postgresql" },
                tenantAccess = new { kind = "selected-tenants", tenantIds = new[] { fixture.Alpha.DefaultTenantId } },
                targetMappings = new[]
                {
                    new
                    {
                        deploymentTargetId = targetId, nodeSelector = Array.Empty<object>(),
                        requiredNodeAffinity = Array.Empty<object>(), preferredNodeAffinity = Array.Empty<object>(),
                        tolerations = Array.Empty<object>(), runtimeClassName = (string?)null,
                    },
                },
                isEnabled = true,
                isDefault = false,
            });
        using var response = await fixture.Api.SendAsync(request, ct);
        Assert.True(
            response.IsSuccessStatusCode,
            $"Compute profile creation returned HTTP {(int)response.StatusCode}.");
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private async Task DeleteComputeProfileAsync(
        string id,
        long revision,
        CancellationToken ct)
    {
        using var timing = _timings.Measure("e2e.cleanup.DeleteComputeProfileAsync");
        using var request = fixture.CreatePlatformAdminRequest(
            HttpMethod.Delete,
            $"/api/v1/platform/compute-profiles/{id}?revision={revision}");
        using var response = await fixture.Api.SendAsync(request, ct);
        Assert.True(
            response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound,
            $"Compute cleanup returned HTTP {(int)response.StatusCode}.");
    }

    private Task WaitForAppliedAsync(
        string route,
        string id,
        CancellationToken token)
    {
        string? last = null;
        return TestWait.UntilAsync(
            async probeToken =>
            {
                using var request = fixture.CreateAuthenticatedRequest(
                    HttpMethod.Get,
                    $"/api/v1/{route}/{id}",
                    fixture.Alpha,
                    fixture.Alpha.DefaultTenantId);
                using var response = await fixture.Api.SendAsync(request, probeToken);
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<JsonElement>(probeToken);
                var placement = result.GetProperty("placement");
                var diagnostic
                    = $"status={placement.GetProperty("status").GetString()}, failureCode={placement.GetProperty("failureCode").GetString()}";
                if (diagnostic != last)
                {
                    output.WriteLine("Database reconciliation: " + diagnostic);
                    last = diagnostic;
                }

                return placement.GetProperty("status").GetString() == "Applied" &&
                    placement.GetProperty("desiredGeneration").GetInt64() ==
                    placement.GetProperty("observedGeneration").GetInt64();
            },
            TimeSpan.FromMinutes(3),
            "Database reconciliation did not apply the current generation.",
            token,
            pollInterval: TimeSpan.FromSeconds(2));
    }

    private async Task DeleteDatabaseAsync(
        string route,
        string id,
        string name,
        CancellationToken token)
    {
        using var timing = _timings.Measure("e2e.cleanup.DeleteDatabaseAsync");
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
        // The job that erases a deleted Redis runs every minute.
        var limit = TimeSpan.FromMinutes(route == "redis-services" ? 3 : 1);
        bounded.CancelAfter(limit);
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Delete,
            $"/api/v1/{route}/{name}",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        using var response = await fixture.Api.SendAsync(request, bounded.Token);
        if (route == "redis-services")
            await fixture.EraseRedisAsync(name, bounded.Token);
        if (!TestDeletion.IsComplete(response.StatusCode))
            await TestWait.UntilAsync(
                async probeToken =>
                {
                    using var read = fixture.CreateAuthenticatedRequest(
                        HttpMethod.Get,
                        $"/api/v1/{route}/{id}",
                        fixture.Alpha,
                        fixture.Alpha.DefaultTenantId);
                    using var remaining = await fixture.Api.SendAsync(read, probeToken);
                    return TestDeletion.IsComplete(remaining.StatusCode);
                },
                limit,
                "The browser database did not finish deletion.",
                bounded.Token,
                pollInterval: TimeSpan.FromSeconds(1));
        await fixture.AssertNoResourcePoliciesAsync(id, bounded.Token);
    }

    private async Task DeleteGroupAsync(string id, CancellationToken token)
    {
        using var timing = _timings.Measure("e2e.cleanup.DeleteGroupAsync");
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Delete,
            $"/api/v1/resource-groups/{id}",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        using var response = await fixture.Api.SendAsync(request, token);
        Assert.True(response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound);
        await fixture.WaitForNamespaceDeletionAsync(id, token);
    }
}
