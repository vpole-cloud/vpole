// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Microsoft.Playwright;
using Pole.Testing;
using Pole.Tests.E2E.Infrastructure;
using Xunit;

namespace Pole.Tests.E2E;

[Collection(PoleE2ECollection.Name)]
public sealed class PublicServiceBindingsJourney(
    PoleE2EFixture fixture
)
{
    private readonly TestTimings _timings = new(typeof(PublicServiceBindingsJourney));

    [Fact]
    public async Task Secret_projection_and_domain_bindings_share_one_public_service()
    {
        using var caseTiming = _timings.Measure("e2e.case");
        using var testEvidence
            = new TestPhaseJournal(nameof(Secret_projection_and_domain_bindings_share_one_public_service)).Activate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var resources = new TestResourceScope("public service bindings journey", timings: _timings);
        await resources.RunAsync(async () =>
        {
            using var secretPhase = _timings.Measure("e2e.public-bindings.secret");
            using var setupPhase = _timings.Measure("e2e.setup");
            var name = $"keys-{Guid.NewGuid():N}"[..18];
            var group = (await SendAsync(
                    HttpMethod.Post,
                    "/api/v1/resource-groups",
                    new { name, description = "Secret browser test", tags = new[] { "e2e" } },
                    token)).GetProperty("id")
                .GetString()!;
            resources.Defer("delete Secret browser group", cleanup => DeleteGroupAsync(group, cleanup));
            // Register this group before service cleanup: detach Secret, delete service, then reservation.
            var domainCleanup = resources.CreateCleanupSequence("public domain reservations");
            var consumerName = $"app-{Guid.NewGuid():N}"[..18];
            var consumer = (await SendAsync(
                    HttpMethod.Post,
                    "/api/v1/web-services",
                    new
                    {
                        name = consumerName,
                        resourceGroup = name,
                        exposure = "Public",
                        tags = new[] { "e2e" },
                        spec = new
                        {
                            image = new
                            {
                                server = "docker.io", name = "nginxinc/nginx-unprivileged", tag = "1.27.5-alpine"
                            },
                            config = new
                            {
                                environmentVariables = new Dictionary<string, string>(),
                                secretEnvironmentReferences = new { },
                                portMappings = new[]
                                    { new { servicePort = 80, targetPort = "8080", protocol = "TCP", name = "http" } },
                            },
                            autoscaling = (object?)null,
                            probes = new { startup = Probe(), liveness = Probe(), readiness = Probe() },
                        },
                        placement = new { },
                        replicas = 1,
                    },
                    token)).GetProperty("id")
                .GetString()!;
            resources.Defer("delete public binding consumer", cleanup => CleanupPublicServiceAsync(consumer, cleanup));
            await fixture.WaitForNamespaceCreationAsync(group, token);
            var endpointPath
                = $"/api/v1/resource-connections/endpoints?resourceType=pole%2Fweb-service&resourceId={consumer}";
            var discovery = await SendAsync(HttpMethod.Get, endpointPath, null, token);
            var endpoint = Assert.Single(discovery.GetProperty("endpoints").EnumerateArray());
            Assert.Equal("http", endpoint.GetProperty("id").GetString());
            Assert.Equal("tcp", endpoint.GetProperty("protocol").GetString());
            Assert.Equal(80, endpoint.GetProperty("port").GetInt32());
            using (var unauthenticated = await fixture.Api.GetAsync(endpointPath, token))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
            }

            using (var foreignRequest = fixture.CreateAuthenticatedRequest(
                       HttpMethod.Get,
                       endpointPath,
                       fixture.Beta,
                       fixture.Beta.DefaultTenantId))
            using (var foreignResponse = await fixture.Api.SendAsync(foreignRequest, token))
            {
                Assert.Equal(HttpStatusCode.NotFound, foreignResponse.StatusCode);
            }

            setupPhase.Dispose();
            using var browserAcquisition = _timings.Measure("e2e.browser.acquire");
            var browserEndpoint = await fixture.GetBrowserEndpointAsync(token);
            using var playwright = await Playwright.CreateAsync();
            var browser = await playwright.Chromium.ConnectAsync(
                browserEndpoint,
                new BrowserTypeConnectOptions { ExposeNetwork = "<loopback>" });
            await using var browserDisposal = _timings.MeasureDisposal(browser, "e2e.browser.dispose");
            var context = await browser.NewContextAsync(
                new BrowserNewContextOptions
                    { ViewportSize = new ViewportSize { Width = 1440, Height = 900 }, IgnoreHTTPSErrors = true });
            await using var contextDisposal = _timings.MeasureDisposal(context, "e2e.browser.context.dispose");
            browserAcquisition.Dispose();
            var page = await BrowserEvidence.NewPageAsync(context);
            await fixture.SignInAsync(page, fixture.Alpha);
            await page.SelectTenantAsync(fixture.Alpha.DefaultTenantId);
            await page.MenuEntry("Secrets").ClickAsync();
            var content = page.Locator("#app-content");
            await content.GetByRole(AriaRole.Heading, new LocatorGetByRoleOptions { Name = "Secrets", Exact = true })
                .WaitForAsync();
            await BrowserWorkspaceReadiness.AssertAsync(page, ConsoleAddress.List, "Secrets");
            await content.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "New secret", Exact = true })
                .ClickAsync();
            await content.GetByLabel("Resource group").SelectOptionAsync(group);
            await content.GetByLabel("Name", new LocatorGetByLabelOptions { Exact = true }).FillAsync(name);
            await content.GetByLabel("Purpose", new LocatorGetByLabelOptions { Exact = true })
                .FillAsync("Application credential projection");
            await content.GetByLabel("Key 1", new LocatorGetByLabelOptions { Exact = true }).FillAsync("password");
            var create = content.GetByRole(
                AriaRole.Button,
                new LocatorGetByRoleOptions { Name = "Create secret", Exact = true });
            await Assertions.Expect(create)
                .ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 20_000 });
            await BrowserWorkspaceReadiness.AssertAsync(page, ConsoleAddress.New, "New secret");
            var initialValue = $"test-{Guid.NewGuid():N}";
            await content.GetByLabel("Value 1", new LocatorGetByLabelOptions { Exact = true }).FillAsync(initialValue);
            var accepted = await page.RunAndWaitForResponseAsync(
                () => create.ClickAsync(),
                response => response.Request.Method == "POST" &&
                    new Uri(response.Url).AbsolutePath.TrimEnd('/') == "/api/v1/secrets");
            Assert.Equal(201, accepted.Status);
            var requestHeaders = await accepted.Request.AllHeadersAsync();
            Assert.True(
                requestHeaders.TryGetValue("authorization", out var authorization) &&
                authorization.StartsWith("Bearer ", StringComparison.Ordinal),
                "The browser write must use its real Keycloak bearer token.");
            var browserToken = authorization!["Bearer ".Length..];
            var secret = (await accepted.JsonAsync())!.Value.GetProperty("id").GetString()!;
            resources.Defer("detach and delete browser Secret", cleanup => CleanupSecretAsync(secret, name, cleanup));
            await content.GetByRole(AriaRole.Heading, new LocatorGetByRoleOptions { Name = name, Exact = true })
                .WaitForAsync();
            await AssertPageExcludesCredentialsAsync(page, secret, [initialValue, browserToken], token);
            await BrowserWorkspaceReadiness.AssertAsync(page, secret, name);
            await content.GetByTestId("section-links")
                .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Used by", Exact = true })
                .ClickAsync();
            await content.GetByRole(
                    AriaRole.Button,
                    new LocatorGetByRoleOptions { Name = "Add resource", Exact = true })
                .ClickAsync();
            var groupInventory = await SendAsync(
                HttpMethod.Get,
                $"/api/v1/resource-groups/{group}/resources?pageNumber=1&pageSize=50",
                null,
                token);
            var consumerRegistration = groupInventory.GetProperty("items")
                .EnumerateArray()
                .Single(item =>
                    item.GetProperty("resourceId").GetString() == consumer &&
                    item.GetProperty("resourceTypeId").GetString() == "pole/web-service");
            await content.GetByLabel("Resource", new LocatorGetByLabelOptions { Exact = true })
                .SelectOptionAsync(consumerRegistration.GetProperty("registrationId").GetString()!);
            var bind = content.GetByRole(
                AriaRole.Button,
                new LocatorGetByRoleOptions { Name = "Give access", Exact = true });
            await Assertions.Expect(bind)
                .ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 20_000 });
            await bind.ClickAsync();
            var deployment = await WaitForProjectionAsync(secret, 1, "Ready", token);
            Assert.True(await fixture.KubernetesSecretExistsAsync(group, $"pole-secret-{secret}-{deployment}", token));
            await BrowserWorkspaceReadiness.AssertAsync(page, secret, name);
            await Assertions.Expect(content.GetByTestId("secret-status"))
                .ToHaveTextAsync("Delivered", new LocatorAssertionsToHaveTextOptions { Timeout = 20_000 });
            await BrowserWorkspaceReadiness.AssertAsync(page, secret, name);
            await content.GetByTestId("section-links")
                .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Values", Exact = true })
                .ClickAsync();
            await BrowserWorkspaceReadiness.AssertAsync(page, secret, name);
            var replacementValue = $"test-{Guid.NewGuid():N}";
            await content.GetByLabel("Value 1", new LocatorGetByLabelOptions { Exact = true })
                .FillAsync(replacementValue);
            await content.GetByRole(
                    AriaRole.Button,
                    new LocatorGetByRoleOptions { Name = "Replace values", Exact = true })
                .ClickAsync();
            await page.GetByRole(AriaRole.Dialog)
                .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Replace values", Exact = true })
                .ClickAsync();
            await WaitForProjectionAsync(secret, 2, "Ready", token);
            await page.ReloadAsync();
            await Assertions.Expect(content.GetByLabel("Value 1", new LocatorGetByLabelOptions { Exact = true }))
                .ToHaveValueAsync("");
            await content.GetByTestId("section-links")
                .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Used by", Exact = true })
                .ClickAsync();
            await AssertPageExcludesCredentialsAsync(
                page,
                secret,
                [initialValue, replacementValue, browserToken],
                token);
            await content.GetByRole(
                    AriaRole.Button,
                    new LocatorGetByRoleOptions { Name = $"Remove access of {consumerName}", Exact = true })
                .ClickAsync();
            await page.GetByRole(AriaRole.Dialog)
                .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Remove access", Exact = true })
                .ClickAsync();
            await WaitForProjectionAsync(secret, 2, "Deleted", token);
            Assert.False(await fixture.KubernetesSecretExistsAsync(group, $"pole-secret-{secret}-{deployment}", token));
            await content.GetByRole(
                    AriaRole.Button,
                    new LocatorGetByRoleOptions { Name = "More actions", Exact = true })
                .ClickAsync();
            await page.GetByRole(AriaRole.Menuitem, new PageGetByRoleOptions { Name = "Delete secret", Exact = true })
                .ClickAsync();
            await page.GetByRole(AriaRole.Dialog)
                .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Delete secret", Exact = true })
                .ClickAsync();
            await content.GetByRole(AriaRole.Heading, new LocatorGetByRoleOptions { Name = "Secrets", Exact = true })
                .WaitForAsync();
            secretPhase.Dispose();
            using (_timings.Measure("e2e.public-bindings.domain"))
            {
                await VerifyDomainBindingsAsync(page, domainCleanup, group, name, consumer, consumerName, token);
            }
        });
    }

    private async Task AssertPageExcludesCredentialsAsync(
        IPage page,
        string id,
        string[] values,
        CancellationToken token)
    {
        var metadata = (await SendAsync(HttpMethod.Get, $"/api/v1/secrets/{id}", null, token)).GetRawText();
        var projections
            = (await SendAsync(HttpMethod.Get, $"/api/v1/secrets/{id}/projections", null, token)).GetRawText();
        var browserState = await page.EvaluateAsync<string>(
            "JSON.stringify({ html: document.documentElement.outerHTML, inputs: Array.from(document.querySelectorAll('input,textarea')).map(x => x.value), local: {...localStorage}, session: {...sessionStorage} })");
        foreach (var value in values.Append(fixture.Alpha.AccessToken))
        {
            Assert.True(
                !metadata.Contains(value, StringComparison.Ordinal),
                "Secret metadata must exclude controlled credential values.");
            Assert.True(
                !projections.Contains(value, StringComparison.Ordinal),
                "Secret projection diagnostics must exclude controlled credential values.");
            Assert.True(
                !browserState.Contains(value, StringComparison.Ordinal),
                "The page DOM and workspace storage must exclude values after the sensitive form unmounts.");
        }
    }

    private static object Probe() => new
    {
        http = new { path = "/", port = "8080" },
        initialDelaySeconds = 0,
        periodSeconds = 3,
        timeoutSeconds = 1,
        successThreshold = 1,
        failureThreshold = 10,
    };

    private async Task<JsonElement> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken token)
    {
        using var request = fixture.CreateAuthenticatedRequest(
            method,
            path,
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await fixture.Api.SendAsync(request, token);
        Assert.True(
            response.IsSuccessStatusCode,
            $"Public bindings API {method} returned HTTP {(int)response.StatusCode}.");
        return response.StatusCode == HttpStatusCode.NoContent
            ? default
            : await response.Content.ReadFromJsonAsync<JsonElement>(token);
    }

    private async Task<string> WaitForProjectionAsync(
        string id,
        int version,
        string health,
        CancellationToken token)
    {
        using var timing = _timings.Measure("e2e.readiness.WaitForProjectionAsync");
        string? deploymentId = null;
        await TestWait.UntilAsync(
            async probeToken =>
            {
                var projections = await SendAsync(
                    HttpMethod.Get,
                    $"/api/v1/secrets/{id}/projections",
                    null,
                    probeToken);
                foreach (var row in projections.EnumerateArray())
                    if (row.GetProperty("health").GetString() == health &&
                        row.GetProperty("desiredVersion").GetInt64() == version && (health == "Deleted" ||
                            row.GetProperty("appliedVersion").GetInt64() == version))
                    {
                        deploymentId = row.GetProperty("resourceDeploymentId").GetString()!;
                        return true;
                    }

                return false;
            },
            TimeSpan.FromMinutes(3),
            "The Secret projection did not reach its expected version and health.",
            token,
            pollInterval: TimeSpan.FromSeconds(1));
        return deploymentId!;
    }

    private async Task CleanupSecretAsync(
        string id,
        string name,
        CancellationToken token)
    {
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Get,
            $"/api/v1/secrets/{id}/usage",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        using var response = await fixture.Api.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return;
        response.EnsureSuccessStatusCode();
        var usage = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        foreach (var row in usage.EnumerateArray())
            await DeleteAsync(
                $"/api/v1/secrets/{name}/bindings/{row.GetProperty("binding").GetProperty("name").GetString()}",
                token);
        // Only this secret has the name, and its deletion is finished with the answer.
        await DeleteAsync($"/api/v1/secrets/{name}", token);
    }

    private async Task CleanupPublicServiceAsync(string id, CancellationToken ct)
    {
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Get,
            $"/api/v1/web-services/{id}",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        using var response = await fixture.Api.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return;
        Assert.True(response.IsSuccessStatusCode, "Public consumer cleanup could not read its owned resource.");
        var service = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var bindings = await SendAsync(HttpMethod.Get, $"/api/v1/web-services/{id}/hostnames", null, ct);
        foreach (var binding in bindings.EnumerateArray().Where(item => Text(item, "kind") == "custom"))
            await DeleteAsync($"/api/v1/web-services/{Text(service, "name")}/hostnames/{Text(binding, "id")}", ct);

        await fixture.RequestWebServiceDeletionAsync(id, fixture.Alpha, fixture.Alpha.DefaultTenantId, ct);
        await WaitForDeletionAsync("web-services", id, ct);
    }

    private async Task DeleteResourceAsync(
        string route,
        string id,
        CancellationToken token)
    {
        using var timing = _timings.Measure("e2e.cleanup.DeleteResourceAsync");
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
        bounded.CancelAfter(TimeSpan.FromMinutes(1));
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Delete,
            $"/api/v1/{route}/{id}",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        using var response = await fixture.Api.SendAsync(request, bounded.Token);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
        {
            var code = await ApiProblemCode.ReadAsync(response, bounded.Token);
            throw new HttpRequestException(
                $"Cleanup DELETE {route} returned HTTP {(int)response.StatusCode} ({code}).",
                null,
                response.StatusCode);
        }

        if (TestDeletion.IsComplete(response.StatusCode))
            return;
        await WaitForDeletionAsync(route, id, token);
    }

    private async Task WaitForDeletionAsync(
        string route,
        string id,
        CancellationToken token)
    {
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
            TimeSpan.FromMinutes(1),
            "The Secret scenario resource did not finish deletion.",
            token,
            pollInterval: TimeSpan.FromSeconds(1));
    }

    private async Task DeleteGroupAsync(string group, CancellationToken token)
    {
        using var timing = _timings.Measure("e2e.cleanup.DeleteGroupAsync");
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Delete,
            $"/api/v1/resource-groups/{group}",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        using var response = await fixture.Api.SendAsync(request, token);
        Assert.True(response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound);
        await fixture.WaitForNamespaceDeletionAsync(group, token);
    }

    private async Task VerifyDomainBindingsAsync(
        IPage page,
        TestResourceCleanupGroup domainCleanup,
        string groupId,
        string groupName,
        string appId,
        string appName,
        CancellationToken ct)
    {
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var zoneTechnicalName = $"zone-{suffix}";
        var aliasTechnicalName = $"api-{suffix}";
        var replacementTechnicalName = $"next-{suffix}";
        using (_timings.Measure("e2e.readiness.public-service"))
        {
            await fixture.WaitForWebServiceReadyAsync(groupId, appName, ct);
        }

        await page.GotoAsync(fixture.ConsoleUrl("domains"));
        var content = page.Locator("#app-content");
        // An empty list repeats the link of its heading.
        await content.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Reserve zone", Exact = true })
            .First
            .ClickAsync();
        await content.GetByLabel("Name", new LocatorGetByLabelOptions { Exact = true }).FillAsync($"ui-{suffix}");
        await content.GetByText("More settings", new LocatorGetByTextOptions { Exact = true }).ClickAsync();
        await content.GetByLabel("Technical name", new LocatorGetByLabelOptions { Exact = true })
            .FillAsync(zoneTechnicalName);
        await Assertions.Expect(
                content.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Reserve zone", Exact = true }))
            .ToBeEnabledAsync();
        await BrowserWorkspaceReadiness.AssertAsync(page, ConsoleAddress.New, "Reserve a domain zone");
        var reservation = await page.RunAndWaitForResponseAsync(
            () => content.GetByRole(
                    AriaRole.Button,
                    new LocatorGetByRoleOptions { Name = "Reserve zone", Exact = true })
                .ClickAsync(),
            response => response.Request.Method == "POST" &&
                new Uri(response.Url).AbsolutePath.TrimEnd('/') == "/api/v1/domain-zones");
        Assert.Equal(201, reservation.Status);
        var zone = (await reservation.JsonAsync())!.Value;
        Assert.Equal(zoneTechnicalName, Text(zone, "technicalName"));
        var zoneId = Text(zone, "id");
        var domain = Text(zone, "domain");
        domainCleanup.Defer(
            "delete browser domain reservation",
            cleanup => DeleteAsync($"/api/v1/domain-zones/{zoneId}", cleanup));
        await content.GetByRole(AriaRole.Heading, new LocatorGetByRoleOptions { Name = domain, Exact = true })
            .WaitForAsync();
        await page.GotoAsync(fixture.ConsoleUrl("web-services", appId, "configuration"));
        await AddAddressAsync(page, zoneId, "api", aliasTechnicalName);
        await page.ReloadAsync();
        var domains = page.GetByRole(AriaRole.Region, new PageGetByRoleOptions { Name = "Domains", Exact = true });
        await domains.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "api." + domain, Exact = true })
            .WaitForAsync();
        await domains.GetByText($"Technical name {aliasTechnicalName}.").WaitForAsync();
        await BrowserWorkspaceReadiness.AssertAsync(page, appId, "Domains");
        await page.GotoAsync(fixture.ConsoleUrl("domains", zoneId));
        await content.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = appName, Exact = true })
            .WaitForAsync();
        await content.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = groupName, Exact = true })
            .WaitForAsync();
        await AssertZoneRemovalAsync(page, "One address uses this zone.", possible: false);
        await BrowserWorkspaceReadiness.AssertAsync(page, zoneId, domain);
        await content.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = appName, Exact = true })
            .ClickAsync();
        // Another address replaces the first one: add the new one, then remove the old one.
        await AddAddressAsync(page, zoneId, "next", replacementTechnicalName);
        await RemoveAddressAsync(page, "api." + domain, stays: "next." + domain);
        await page.ReloadAsync();
        await domains.GetByText($"Technical name {replacementTechnicalName}.").WaitForAsync();
        Assert.Equal(
            0,
            await domains.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "api." + domain, Exact = true })
                .CountAsync());
        await RemoveAddressAsync(page, "next." + domain, stays: null);
        Assert.Equal(appId, Text(await SendAsync(HttpMethod.Get, $"/api/v1/web-services/{appId}", null, ct), "id"));
        await page.GotoAsync(fixture.ConsoleUrl("domains", zoneId));
        await AssertZoneRemovalAsync(page, "No address uses this zone.", possible: true);
    }

    /// <summary>Opens the question about the removal of the open zone, and leaves the zone as it is.</summary>
    private static async Task AssertZoneRemovalAsync(
        IPage page,
        string text,
        bool possible)
    {
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "More actions", Exact = true })
            .ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new PageGetByRoleOptions { Name = "Remove zone", Exact = true })
            .ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog);
        await dialog.GetByText(text).WaitForAsync();
        await Assertions.Expect(
                dialog.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Remove zone", Exact = true }))
            .ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Enabled = possible });
        await dialog.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Cancel", Exact = true })
            .ClickAsync();
    }

    private static async Task AddAddressAsync(
        IPage page,
        string zoneId,
        string name,
        string technicalName)
    {
        var domains = page.GetByRole(AriaRole.Region, new PageGetByRoleOptions { Name = "Domains", Exact = true });
        await domains.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Add an address", Exact = true })
            .ClickAsync();
        var address = domains.GetByRole(
            AriaRole.Group,
            new LocatorGetByRoleOptions { Name = "New address", Exact = true });
        await address.GetByLabel("Name", new LocatorGetByLabelOptions { Exact = true }).FillAsync(name);
        await address.GetByLabel("Zone", new LocatorGetByLabelOptions { Exact = true }).SelectOptionAsync(zoneId);
        await address.GetByLabel("Technical name", new LocatorGetByLabelOptions { Exact = true })
            .FillAsync(technicalName);
        var requestsStarted = 0;
        page.Request += (_, request) =>
        {
            if (request.Method == "POST" &&
                new Uri(request.Url).AbsolutePath.EndsWith("/hostnames", StringComparison.Ordinal))
                Interlocked.Increment(ref requestsStarted);
        };
        IResponse added;
        try
        {
            added = await page.RunAndWaitForResponseAsync(
                () => address.GetByRole(
                        AriaRole.Button,
                        new LocatorGetByRoleOptions { Name = "Add address", Exact = true })
                    .ClickAsync(),
                response => response.Request.Method == "POST" &&
                    new Uri(response.Url).AbsolutePath.EndsWith("/hostnames", StringComparison.Ordinal));
        }
        catch (Exception failure) when (failure is TimeoutException or PlaywrightException)
        {
            // Record only a count: headers and mutation payloads may contain private data.
            throw new InvalidOperationException(
                $"The new address did not receive its awaited response. Matching requests started: {Volatile.Read(ref requestsStarted)}.",
                failure);
        }

        Assert.Equal(202, added.Status);
        await Assertions.Expect(address).ToHaveCountAsync(0);
    }

    /// <param name="stays">Another address that the question has to name, when the test knows one.</param>
    private static async Task RemoveAddressAsync(
        IPage page,
        string hostname,
        string? stays)
    {
        var remove = page.GetByRole(
            AriaRole.Button,
            new PageGetByRoleOptions { Name = $"Remove {hostname}", Exact = true });
        await remove.ClickAsync();
        var question = page.GetByRole(AriaRole.Dialog);
        if (stays is not null)
            await question.GetByText(stays, new LocatorGetByTextOptions { Exact = true }).WaitForAsync();
        var removed = await page.RunAndWaitForResponseAsync(
            () => question.GetByRole(
                    AriaRole.Button,
                    new LocatorGetByRoleOptions { Name = "Remove address", Exact = true })
                .ClickAsync(),
            response => response.Request.Method == "DELETE" &&
                new Uri(response.Url).AbsolutePath.Contains("/hostnames/", StringComparison.Ordinal));
        Assert.Equal(202, removed.Status);
        await Assertions.Expect(remove).ToHaveCountAsync(0);
    }

    private static string Text(JsonElement value, string property) => value.GetProperty(property).GetString()!;

    private async Task DeleteAsync(string path, CancellationToken ct)
    {
        using var timing = _timings.Measure("e2e.cleanup.DeleteAsync");
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Delete,
            path,
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        using var response = await fixture.Api.SendAsync(request, ct);
        Assert.True(
            response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound,
            $"Domain cleanup returned HTTP {(int)response.StatusCode}.");
    }
}
