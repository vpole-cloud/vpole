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

/// <summary>
///     A member of selected groups only: Member in one group, Viewer in another and nothing in a third. The roles
///     decide the API, search and the console, and a change reaches the member's open page without a reload.
/// </summary>
[Collection(PoleE2ECollection.Name)]
public sealed class ResourceGroupRolesJourney(
    PoleE2EFixture fixture
)
{
    private static readonly TimeSpan RealtimeWait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Group_roles_scope_the_api_search_and_console_and_a_change_reaches_an_open_page()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = budget.Token;
        using var evidence
            = new TestPhaseJournal(
                    nameof(Group_roles_scope_the_api_search_and_console_and_a_change_reaches_an_open_page))
                .Activate();
        var tenantId = fixture.Alpha.DefaultTenantId;
        // Group names have at most 20 characters.
        var prefix = $"rg{Guid.NewGuid():N}"[..10];
        var resources = new TestResourceScope("resource group roles journey");
        await resources.RunAsync(async () =>
        {
            var member = await CreateGroupAsync($"{prefix}-member", resources, ct);
            var viewer = await CreateGroupAsync($"{prefix}-viewer", resources, ct);
            var hidden = await CreateGroupAsync($"{prefix}-hidden", resources, ct);
            resources.Defer("remove the member of selected groups", RemoveBetaAsync);
            var membership = await fixture.InviteAndJoinAsync(
                tenantId,
                fixture.Alpha,
                fixture.Beta,
                null,
                [(member, TenantRole.Member), (viewer, TenantRole.Viewer)],
                ct);
            Assert.Equal(JsonValueKind.Null, membership.GetProperty("role").ValueKind);

            // API: the groups list, a hidden group's own 404, and writes by the role in each group.
            Assert.Equal(
                new HashSet<string> { member, viewer },
                (await ReadGroupIdsAsync(prefix, ct)).ToHashSet());
            Assert.Equal(HttpStatusCode.NotFound, await BetaStatusAsync(HttpMethod.Get, hidden, null, ct));
            Assert.Equal(HttpStatusCode.OK, await UpdateAsBetaAsync(member, ct));
            Assert.Equal(HttpStatusCode.Forbidden, await UpdateAsBetaAsync(viewer, ct));

            // Search finds both visible groups by name once indexed. The hidden group is checked only once the
            // owner finds it, so its absence proves the read scope rather than a late index.
            await TestWait.UntilAsync(
                async token =>
                    (await SearchAsync(fixture.Alpha, $"{prefix}-hidden", token)).Contains(hidden) &&
                    (await SearchAsync(fixture.Beta, $"{prefix}-member", token)).Contains(member) &&
                    (await SearchAsync(fixture.Beta, $"{prefix}-viewer", token)).Contains(viewer),
                TimeSpan.FromMinutes(1),
                "Search did not index the three groups.",
                ct,
                TimeSpan.FromSeconds(1));
            Assert.DoesNotContain(hidden, await SearchAsync(fixture.Beta, $"{prefix}-hidden", ct));

            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.ConnectAsync(
                await fixture.GetBrowserEndpointAsync(ct),
                new BrowserTypeConnectOptions { ExposeNetwork = "<loopback>" });

            // Console: the member sees their two groups, with editing only where they are a Member.
            await using var memberContext = await browser.NewContextAsync();
            var page = await BrowserEvidence.NewPageAsync(memberContext);
            await SignInAsync(page, fixture.Beta);
            var tenant = page.GetByRole(AriaRole.Combobox, new() { Name = "Tenant", Exact = true });
            await tenant.SelectOptionAsync(tenantId);
            // The top band names the tenant and, without a tenant-wide role, "Selected groups".
            await Assertions.Expect(page.GetByRole(AriaRole.Banner)).ToContainTextAsync("· Selected groups");
            await Assertions.Expect(Button(page, "Members")).ToHaveCountAsync(0);
            await Button(page, "Resource groups").ClickAsync();
            var memberRow = page.GetByTestId($"resource-row-{member}");
            var viewerRow = page.GetByTestId($"resource-row-{viewer}");
            await Assertions.Expect(Button(memberRow, "Edit")).ToBeVisibleAsync();
            await Assertions.Expect(Button(viewerRow, "Inspect")).ToBeVisibleAsync();
            await Assertions.Expect(page.GetByTestId($"resource-row-{hidden}")).ToHaveCountAsync(0);

            // The owner lowers the Member role in the console while the member's page stays open.
            await using var ownerContext = await browser.NewContextAsync();
            var owner = await BrowserEvidence.NewPageAsync(ownerContext);
            await SignInAsync(owner, fixture.Alpha);
            await Assertions.Expect(owner.GetByRole(AriaRole.Combobox, new() { Name = "Tenant", Exact = true }))
                .ToHaveValueAsync(tenantId);
            await Button(owner, "Members").ClickAsync();
            await owner.GetByRole(
                    AriaRole.Button,
                    new() { Name = $"Edit access of {fixture.Beta.Email}", Exact = true })
                .ClickAsync();
            var dialog = owner.GetByRole(AriaRole.Dialog, new() { Name = $"Access of {fixture.Beta.Email}" });
            await dialog.GetByLabel(
                    $"Role in group {await RowOfAsync(dialog, member)}",
                    new() { Exact = true })
                .SelectOptionAsync("Viewer");
            var saved = await owner.RunAndWaitForResponseAsync(
                () => Button(dialog, "Save access").ClickAsync(),
                response => response.Request.Method == "PUT" &&
                    new Uri(response.Url).AbsolutePath.StartsWith(
                        $"/api/v1/tenants/{tenantId}/members/",
                        StringComparison.Ordinal));
            Assert.Equal(200, saved.Status);

            await Assertions.Expect(Button(memberRow, "Inspect"))
                .ToBeVisibleAsync(new() { Timeout = (float)RealtimeWait.TotalMilliseconds });
            Assert.Equal(HttpStatusCode.Forbidden, await UpdateAsBetaAsync(member, ct));
        });
    }

    private static ILocator Button(IPage page, string name) =>
        page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

    private static ILocator Button(ILocator scope, string name) =>
        scope.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

    private async Task SignInAsync(IPage page, TestUser user)
    {
        await page.GotoAsync(fixture.FrontendBaseAddress.AbsoluteUri);
        await Button(page, "Log in").ClickAsync();
        await page.GetByLabel("Username or email").FillAsync(user.Email);
        await page.GetByLabel("Password", new() { Exact = true }).FillAsync(user.Password);
        await Button(page, "Sign In").ClickAsync();
    }

    /// <summary>The 1-based row of the access editor that holds the group.</summary>
    private static async Task<int> RowOfAsync(ILocator dialog, string resourceGroupId)
    {
        for (var row = 1; row <= 2; row++)
        {
            if (await dialog.GetByLabel($"Group {row}", new() { Exact = true }).InputValueAsync() ==
                resourceGroupId)
                return row;
        }

        throw new InvalidOperationException("The access editor does not list the group.");
    }

    private async Task<string> CreateGroupAsync(string name, TestResourceScope resources, CancellationToken ct)
    {
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Post,
            "/api/v1/resource-groups",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        request.Content = JsonContent.Create(new { name, description = "Group roles journey", tags = new[] { "e2e" } });
        using var response = await fixture.Api.SendAsync(request, ct);
        Assert.True(response.IsSuccessStatusCode, $"The group {name} must be created.");
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
        resources.Defer($"delete group {name}", token => DeleteGroupAsync(id, token));
        return id;
    }

    private async Task DeleteGroupAsync(string resourceGroupId, CancellationToken ct)
    {
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Delete,
            $"/api/v1/resource-groups/{resourceGroupId}",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        using var response = await fixture.Api.SendAsync(request, ct);
        Assert.True(response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound);
        await fixture.WaitForNamespaceDeletionAsync(resourceGroupId, ct);
    }

    private async Task RemoveBetaAsync(CancellationToken ct)
    {
        var tenantId = fixture.Alpha.DefaultTenantId;
        var members = await fixture.GetMembersAsync(tenantId, fixture.Alpha, ct);
        foreach (var entry in members.EnumerateArray()
                     .Where(item => item.GetProperty("userId").GetString() == fixture.Beta.KeycloakUserId))
        {
            using var request = fixture.CreateAuthenticatedRequest(
                HttpMethod.Delete,
                $"/api/v1/tenants/{tenantId}/members/{entry.GetProperty("id").GetString()}",
                fixture.Alpha);
            using var response = await fixture.Api.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
        }
    }

    private async Task<IReadOnlyList<string>> ReadGroupIdsAsync(string search, CancellationToken ct)
    {
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Get,
            $"/api/v1/resource-groups?search={Uri.EscapeDataString(search)}&pageNumber=1&pageSize=20",
            fixture.Beta,
            fixture.Alpha.DefaultTenantId);
        using var response = await fixture.Api.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return page.GetProperty("items")
            .EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()!)
            .ToArray();
    }

    private async Task<HashSet<string>> SearchAsync(TestUser user, string query, CancellationToken ct)
    {
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Get,
            $"/api/v1/search?query={Uri.EscapeDataString(query)}&pageNumber=1&pageSize=20",
            user,
            fixture.Alpha.DefaultTenantId);
        using var response = await fixture.Api.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
        return document.RootElement
            .GetProperty("items")
            .EnumerateArray()
            .Select(item => item.GetProperty("sourceId").GetString()!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private Task<HttpStatusCode> UpdateAsBetaAsync(string resourceGroupId, CancellationToken ct) => BetaStatusAsync(
        HttpMethod.Put,
        resourceGroupId,
        new { description = $"Updated {Guid.NewGuid():N}", tags = new[] { "e2e" } },
        ct);

    private async Task<HttpStatusCode> BetaStatusAsync(
        HttpMethod method,
        string resourceGroupId,
        object? body,
        CancellationToken ct)
    {
        using var request = fixture.CreateAuthenticatedRequest(
            method,
            $"/api/v1/resource-groups/{resourceGroupId}",
            fixture.Beta,
            fixture.Alpha.DefaultTenantId);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await fixture.Api.SendAsync(request, ct);
        return response.StatusCode;
    }
}
