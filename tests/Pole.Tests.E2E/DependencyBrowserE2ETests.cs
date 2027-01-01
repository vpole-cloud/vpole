// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Pole.Testing;
using Pole.Tests.E2E.Infrastructure;
using Xunit;

namespace Pole.Tests.E2E;

[Collection(PoleE2ECollection.Name)]
public sealed class DependencyBrowserE2ETests(
    PoleE2EFixture fixture
)
{
    private readonly TestTimings _timings = new(typeof(DependencyBrowserE2ETests));

    [Fact]
    [RequiresDataPlane]
    public async Task
        Application_dependencies_restore_partial_steps_and_allow_real_SQL_and_Redis_only_after_network_declarations()
    {
        using var caseTiming = _timings.Measure("e2e.case");
        using var setupTiming = _timings.Measure("e2e.setup");
        using var testEvidence = new TestPhaseJournal(
                nameof(
                    Application_dependencies_restore_partial_steps_and_allow_real_SQL_and_Redis_only_after_network_declarations))
            .Activate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var ct = timeout.Token;
        using (_timings.Measure("e2e.source-build.infrastructure.ready"))
        {
            await fixture.EnsureSourceBuildInfrastructureReadyAsync(ct);
        }

        var resources = new TestResourceScope("application dependency browser E2E", TimeSpan.FromMinutes(5), _timings);
        await resources.RunAsync(async () =>
        {
            resources.Defer(
                "restore sample source revision",
                async cleanup =>
                {
                    using var response = await fixture.Stub.PostAsJsonAsync(
                        "/__e2e/revision",
                        new { revision = "v1" },
                        cleanup);
                    response.EnsureSuccessStatusCode();
                });
            using (var revision = await fixture.Stub.PostAsJsonAsync(
                       "/__e2e/revision",
                       new { revision = "dependencies" },
                       ct))
            {
                revision.EnsureSuccessStatusCode();
            }

            var suffix = Guid.NewGuid().ToString("N")[..10];
            var groupName = $"deps-{suffix}";
            var group = await SendAsync(
                HttpMethod.Post,
                "/api/v1/resource-groups",
                new { name = groupName, description = "Dependency browser test", tags = new[] { "e2e" } },
                ct);
            var groupId = Text(group, "id");
            resources.Defer("delete dependency group", cleanup => DeleteGroupAsync(groupId, cleanup));
            var profile = await PrepareStorageAsync(ct);
            var profileId = Text(profile, "id");
            resources.Defer(
                "disable dependency storage profile",
                cleanup => PlatformTestProfiles.DisableStorageAsync(fixture, profileId, cleanup));
            var pgName = $"pg-{suffix}";
            var pg = await SendAsync(
                HttpMethod.Post,
                "/api/v1/postgres",
                new
                {
                    name = pgName,
                    resourceGroup = groupName,
                    version = 17,
                    instances = 1,
                    storage = new { sizeGb = 1, profile = Text(profile, "technicalName") },
                    password = $"test-{Guid.NewGuid():N}",
                },
                ct);
            var pgId = Text(pg, "id");
            resources.Defer(
                "delete dependency PostgreSQL",
                cleanup => DeleteResourceAsync("postgres", pgId, cleanup, pgName));
            var redisName = $"redis-{suffix}";
            var redis = await SendAsync(
                HttpMethod.Post,
                "/api/v1/redis-services",
                new
                {
                    name = redisName,
                    resourceGroup = groupName,
                    storage = new { sizeGb = 1, profile = Text(profile, "technicalName") },
                    tags = new[] { "e2e" },
                },
                ct);
            var redisId = Text(redis, "redisId");
            resources.Defer(
                "delete dependency Redis",
                cleanup => DeleteResourceAsync("redis-services", redisId, cleanup, redisName));
            var pgReady = await WaitDatabaseAsync("postgres", pgId, ct);
            var redisReady = await WaitDatabaseAsync("redis-services", redisId, ct);
            var pgEndpoint = pgReady.GetProperty("placement").GetProperty("endpoints")[0];
            var redisEndpoint = redisReady.GetProperty("placement").GetProperty("endpoints")[0];
            var literal = new Dictionary<string, string>
            {
                ["PGHOST"] = Text(pgEndpoint, "host"),
                ["PGPORT"] = pgEndpoint.GetProperty("port").GetInt32().ToString(),
                ["PGDATABASE"] = "postgres",
                ["REDISHOST"] = Text(redisEndpoint, "host"),
                ["REDISPORT"] = redisEndpoint.GetProperty("port").GetInt32().ToString(),
                ["REDISDB"] = "0",
            };
            var appName = $"app-{suffix}";
            var app = await SendAsync(
                HttpMethod.Post,
                "/api/v1/web-services",
                new
                {
                    name = appName,
                    resourceGroup = groupName,
                    exposure = "Private",
                    creationMode = "SourceBuild",
                    tags = new[] { "e2e" },
                    spec = new
                    {
                        image = (object?)null,
                        config = new
                        {
                            environmentVariables = literal,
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
                ct);
            var appId = Text(app, "id");
            var deliveryCleanup = resources.CreateCleanupSequence("dependency source delivery");
            string? cleanupSourceId = null;
            string? cleanupConfigurationId = null;
            deliveryCleanup.Defer(
                "delete dependency application",
                async cleanup =>
                {
                    await fixture.RequestWebServiceDeletionAsync(
                        appId,
                        fixture.Alpha,
                        fixture.Alpha.DefaultTenantId,
                        cleanup);
                    await WaitForResourceDeletionAsync("web-services", appId, cleanup);
                });
            deliveryCleanup.Defer(
                "delete dependency probe build configuration",
                cleanup => cleanupConfigurationId is null
                    ? Task.CompletedTask
                    : DeleteIfPresentAsync($"/api/v1/source-build-configurations/{cleanupConfigurationId}", cleanup));
            deliveryCleanup.Defer(
                "unlink dependency probe source",
                cleanup => cleanupSourceId is null
                    ? Task.CompletedTask
                    : DeleteIfPresentAsync($"/api/v1/source-repositories/{cleanupSourceId}", cleanup));
            var providerConnectionId = await EnsureGitHubAsync(ct);
            var repositoryPath = $"/api/v1/git-provider-connections/{providerConnectionId}/repositories/9001";
            var analyzed = await SendAsync(HttpMethod.Post, repositoryPath + "/analysis", new { branch = "main" }, ct);
            var candidate = analyzed.GetProperty("candidates")
                .EnumerateArray()
                .First(item => Text(item, "dockerfilePreview").Contains("sdk:10.0", StringComparison.Ordinal));
            var source = await SendAsync(
                HttpMethod.Post,
                repositoryPath + "/links",
                new { technicalName = $"dependency-source-{suffix}", branch = "main" },
                ct);
            var sourceId = Text(source, "id");
            cleanupSourceId = sourceId;

            var configuration = await SendAsync(
                HttpMethod.Post,
                "/api/v1/source-build-configurations",
                new
                {
                    technicalName = $"dependency-build-{suffix}",
                    sourceRepositoryId = sourceId,
                    webServiceId = appId,
                    recipe = new { dockerfile = Text(candidate, "dockerfilePreview") },
                },
                ct);
            var configurationId = Text(configuration, "id");
            cleanupConfigurationId = configurationId;
            var job = await SendAsync(
                HttpMethod.Post,
                $"/api/v1/source-build-configurations/{configurationId}/builds",
                new { },
                ct);
            await WaitBuildAsync(Text(job, "id"), ct);
            using (_timings.Measure("e2e.namespace.ready"))
            {
                await fixture.WaitForNamespaceCreationAsync(groupId, ct);
            }

            using (_timings.Measure("e2e.web-service.ready"))
            {
                await fixture.WaitForWebServiceReadyAsync(groupId, appName, ct);
            }

            var secrets = await SendAsync(HttpMethod.Get, "/api/v1/secrets/?limit=50", null, ct);
            var credential = secrets.GetProperty("items")
                .EnumerateArray()
                .Single(item =>
                    item.TryGetProperty("managedBy", out var owner) && owner.ValueKind == JsonValueKind.Object &&
                    Text(owner, "resourceId") == pgId);
            var secretId = Text(credential, "id");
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
                    { ViewportSize = new ViewportSize { Width = 1440, Height = 900 }, IgnoreHTTPSErrors = true });
            await using var contextDisposal = _timings.MeasureDisposal(context, "e2e.browser.context.dispose");
            var page = await BrowserEvidence.NewPageAsync(context);
            await LoginAsync(page);
            var content = page.Locator("#app-content");

            // The saved addresses alone open nothing.
            await WaitProbeAsync(groupId, appName, "MissingConfiguration", "ConnectionRejected", ct);

            // A connection that stopped halfway: the password is shared and used, and the network is still closed.
            var bindings = $"/api/v1/secrets/{Text(credential, "name")}/bindings";
            await SendAsync(
                HttpMethod.Post,
                bindings,
                new { name = appName, consumer = new { kind = "WebService", name = appName } },
                ct);
            resources.Defer(
                "detach dependency credential sharing",
                cleanup => DeleteIfPresentAsync($"{bindings}/{appName}", cleanup));
            await UpdateConfigurationAsync(
                appId,
                config => config["secretEnvironmentReferences"] = new JsonObject
                {
                    ["PGUSER"] = new JsonObject { ["secret"] = Text(credential, "name"), ["key"] = "username" },
                    ["PGPASSWORD"] = new JsonObject { ["secret"] = Text(credential, "name"), ["key"] = "password" },
                },
                ct);
            await WaitProbeAsync(groupId, appName, "ConnectionRejected", "ConnectionRejected", ct);

            await page.GotoAsync(fixture.ConsoleUrl("web-services", appId, "connections"));
            await BrowserWorkspaceReadiness.AssertAsync(page, appId, "Connections", "Connections");
            var postgres = Connection(content, pgName);
            await Assertions.Expect(postgres).ToContainTextAsync("Not complete");
            await Assertions.Expect(Variables(postgres)).ToHaveCountAsync(2);
            await postgres.GetByRole(
                    AriaRole.Link,
                    new LocatorGetByRoleOptions { Name = $"Finish {pgName}", Exact = true })
                .ClickAsync();
            // Only the network: the application still reads the literal addresses.
            var pgConnection = $"postgres-{suffix}";
            await NameConnectionAsync(content, pgName, pgConnection);
            resources.Defer(
                "delete PostgreSQL network declaration",
                cleanup => DeleteIfPresentAsync($"/api/v1/resource-connections/{pgConnection}", cleanup));
            await ConnectAsync(page, content, "Connect", pgName);
            await WaitProbeAsync(groupId, appName, "Succeeded", "ConnectionRejected", ct);

            await content.GetByRole(
                    AriaRole.Link,
                    new LocatorGetByRoleOptions { Name = "Connect a resource", Exact = true })
                .ClickAsync();
            await content.GetByLabel("Find by name").FillAsync(redisName);
            await content.GetByRole(AriaRole.Radio, new LocatorGetByRoleOptions { Name = redisName }).CheckAsync();
            await FillVariablesAsync(content, redisName, ("Host", ""), ("Port", ""), ("Database index", ""));
            var redisConnection = $"redis-{suffix}";
            await NameConnectionAsync(content, redisName, redisConnection);
            resources.Defer(
                "delete Redis network declaration",
                cleanup => DeleteIfPresentAsync($"/api/v1/resource-connections/{redisConnection}", cleanup));
            await ConnectAsync(page, content, "Connect", redisName);
            await WaitProbeAsync(groupId, appName, "Succeeded", "Succeeded", ct);

            // Remove the literal addresses before the connections give theirs under the same names.
            var latest = await SendAsync(HttpMethod.Get, $"/api/v1/web-services/{appId}", null, ct);
            var artifact = latest.GetProperty("spec").GetProperty("imageAuthority");
            Assert.Equal("DeliveredSourceBuild", Text(artifact, "mode"));
            await UpdateConfigurationAsync(appId, config => config["environmentVariables"] = new JsonObject(), ct);
            var updated = await SendAsync(HttpMethod.Get, $"/api/v1/web-services/{appId}", null, ct);
            var updatedSpec = updated.GetProperty("spec");
            Assert.Equal(JsonValueKind.Object, updatedSpec.GetProperty("image").ValueKind);
            Assert.Equal(Text(artifact, "digest"), Text(updatedSpec.GetProperty("imageAuthority"), "digest"));

            await ReloadConnectionsAsync(page, appId);
            await EditAsync(content, pgName);
            await FillVariablesAsync(
                content,
                pgName,
                ("Host", "PGHOST"),
                ("Port", "PGPORT"),
                ("Database", "PGDATABASE"));
            await ConnectAsync(page, content, "Save and roll out", pgName);
            await EditAsync(content, redisName);
            await FillVariablesAsync(
                content,
                redisName,
                ("Host", "REDISHOST"),
                ("Port", "REDISPORT"),
                ("Database index", "REDISDB"));
            await ConnectAsync(page, content, "Save and roll out", redisName);
            await WaitForLogicalEnvironmentAsync(groupId, appName, ct);
            await fixture.WaitForWebServiceReadyAsync(groupId, appName, ct);
            await WaitProbeAsync(groupId, appName, "Succeeded", "Succeeded", ct);

            await ReloadConnectionsAsync(page, appId);
            foreach (var (name, count) in new[] { (pgName, 5), (redisName, 3) })
            {
                await Assertions.Expect(Connection(content, name))
                    .ToContainTextAsync("Connected", new LocatorAssertionsToContainTextOptions { Timeout = 30_000 });
                await Assertions.Expect(Variables(Connection(content, name))).ToHaveCountAsync(count);
            }

            await DisconnectAsync(page, content, redisName);
            await WaitProbeAsync(groupId, appName, "Succeeded", "MissingConfiguration", ct);
            // The address alone does not bring the access back.
            await UpdateConfigurationAsync(
                appId,
                config => config["environmentVariables"] = new JsonObject
                {
                    ["REDISHOST"] = literal["REDISHOST"],
                    ["REDISPORT"] = literal["REDISPORT"],
                    ["REDISDB"] = literal["REDISDB"],
                },
                ct);
            await WaitProbeAsync(groupId, appName, "Succeeded", "ConnectionRejected", ct);
            await DisconnectAsync(page, content, pgName);
            await WaitProbeAsync(groupId, appName, "MissingConfiguration", "ConnectionRejected", ct);
            var usage = await SendAsync(HttpMethod.Get, $"/api/v1/secrets/{secretId}/usage", null, ct);
            Assert.DoesNotContain(
                usage.EnumerateArray(),
                item => Text(item.GetProperty("binding"), "consumerId") == appId);
            Assert.Equal(
                "Active",
                Text(await SendAsync(HttpMethod.Get, $"/api/v1/postgres/{pgId}", null, ct), "lifecycle"));
            Assert.Equal(
                secretId,
                Text(await SendAsync(HttpMethod.Get, $"/api/v1/secrets/{secretId}", null, ct), "id"));
        });
    }

    private async Task<JsonElement> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken ct)
    {
        using var request = fixture.CreateAuthenticatedRequest(
            method,
            path,
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await fixture.Api.SendAsync(request, ct);
        Assert.True(
            response.IsSuccessStatusCode,
            $"Dependency API {method} {path} returned HTTP {(int)response.StatusCode}.");
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private async Task DeleteIfPresentAsync(string path, CancellationToken ct)
    {
        using var timing = _timings.Measure("e2e.cleanup.DeleteIfPresentAsync");
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Delete,
            path,
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        using var response = await fixture.Api.SendAsync(request, ct);
        Assert.True(
            response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound,
            $"Dependency cleanup returned HTTP {(int)response.StatusCode}.");
    }

    private async Task DeleteResourceAsync(
        string route,
        string id,
        CancellationToken ct,
        string? name = null)
    {
        using var timing = _timings.Measure("e2e.cleanup.DeleteResourceAsync");
        await DeleteIfPresentAsync($"/api/v1/{route}/{name ?? id}", ct);
        if (route is "redis-services" or "postgres")
            await fixture.EraseDatabaseAsync(route, name!, ct);
        await WaitForResourceDeletionAsync(route, id, ct);
    }

    private async Task WaitForResourceDeletionAsync(
        string route,
        string id,
        CancellationToken ct)
    {
        await TestWait.UntilAsync(
            async probeToken =>
            {
                using var request = fixture.CreateAuthenticatedRequest(
                    HttpMethod.Get,
                    $"/api/v1/{route}/{id}",
                    fixture.Alpha,
                    fixture.Alpha.DefaultTenantId);
                using var response = await fixture.Api.SendAsync(request, probeToken);
                return TestDeletion.IsComplete(response.StatusCode);
            },
            TimeSpan.FromMinutes(3),
            "The dependency resource did not finish deletion.",
            ct,
            pollInterval: TimeSpan.FromSeconds(2));
        await fixture.AssertNoResourcePoliciesAsync(id, ct);
    }

    private async Task DeleteGroupAsync(string id, CancellationToken ct)
    {
        using var timing = _timings.Measure("e2e.cleanup.DeleteGroupAsync");
        await TestWait.UntilAsync(
            async probeToken =>
            {
                using var request = fixture.CreateAuthenticatedRequest(
                    HttpMethod.Delete,
                    $"/api/v1/resource-groups/{id}",
                    fixture.Alpha,
                    fixture.Alpha.DefaultTenantId);
                using var response = await fixture.Api.SendAsync(request, probeToken);
                if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
                    return true;
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                return false;
            },
            TimeSpan.FromMinutes(3),
            "The dependency resource group did not finish cleanup.",
            ct,
            pollInterval: TimeSpan.FromSeconds(2));
        await fixture.WaitForNamespaceDeletionAsync(id, ct);
    }

    private async Task<JsonElement> WaitDatabaseAsync(
        string route,
        string id,
        CancellationToken ct)
    {
        using var timing = _timings.Measure(route == "postgres" ? "e2e.postgres.ready" : "e2e.redis.ready");
        JsonElement result = default;
        await TestWait.UntilAsync(
            async probeToken =>
            {
                result = await SendAsync(HttpMethod.Get, $"/api/v1/{route}/{id}", null, probeToken);
                var placement = result.GetProperty("placement");
                return Text(placement, "status") == "Applied" &&
                    placement.GetProperty("observedGeneration").GetInt64() ==
                    placement.GetProperty("desiredGeneration").GetInt64();
            },
            TimeSpan.FromMinutes(3),
            "The dependency database did not reach Applied.",
            ct,
            pollInterval: TimeSpan.FromSeconds(2));
        return result;
    }

    private Task WaitBuildAsync(string id, CancellationToken ct) => TestWait.UntilAsync(
        async probeToken =>
        {
            var job = await SendAsync(HttpMethod.Get, $"/api/v1/source-build-jobs/{id}", null, probeToken);
            var status = Text(job.GetProperty("state"), "status");
            Assert.NotEqual("failed", status);
            return status == "succeeded";
        },
        TimeSpan.FromMinutes(8),
        "The dependency probe source build did not complete.",
        ct,
        pollInterval: TimeSpan.FromSeconds(2));

    private Task WaitProbeAsync(
        string group,
        string app,
        string postgres,
        string redis,
        CancellationToken ct) => TestWait.UntilAsync(
        async probeToken =>
        {
            try
            {
                return await fixture.ProbeApplicationDependenciesAsync(group, app, probeToken) == (postgres, redis);
            }
            catch (HttpRequestException exception) when (exception.StatusCode is null)
            {
                // The rollout ended the pod that this port forward had chosen. The next attempt finds the new one.
                return false;
            }
        },
        TimeSpan.FromMinutes(3),
        "The application did not report the expected PostgreSQL and Redis operation outcomes.",
        ct,
        pollInterval: TimeSpan.FromSeconds(2));

    private Task WaitForLogicalEnvironmentAsync(
        string group,
        string app,
        CancellationToken ct)
    {
        // Every web service also gets the two OpenTelemetry variables.
        var expected = new[]
        {
            "OTEL_RESOURCE_ATTRIBUTES", "OTEL_SERVICE_NAME", "PGDATABASE", "PGHOST", "PGPASSWORD", "PGPORT", "PGUSER",
            "REDISDB", "REDISHOST", "REDISPORT",
        };
        return TestWait.UntilAsync(
            async probeToken =>
            {
                var deployment = await fixture.GetWebServiceDeploymentAsync(group, app, probeToken);
                var container = deployment.GetProperty("spec")
                    .GetProperty("template")
                    .GetProperty("spec")
                    .GetProperty("containers")[0];
                if (!container.TryGetProperty("env", out var environment) || !environment.EnumerateArray()
                        .Select(item => Text(item, "name"))
                        .Order(StringComparer.Ordinal)
                        .SequenceEqual(expected))
                    return false;
                Assert.All(
                    environment.EnumerateArray().Where(item => Text(item, "name") is "PGUSER" or "PGPASSWORD"),
                    item => Assert.True(item.GetProperty("valueFrom").TryGetProperty("secretKeyRef", out _)));
                return true;
            },
            TimeSpan.FromMinutes(3),
            "The application deployment did not receive all logical dependency references.",
            ct,
            pollInterval: TimeSpan.FromSeconds(2));
    }

    private async Task<JsonElement> PrepareStorageAsync(CancellationToken ct)
    {
        async Task<JsonElement> Admin(
            HttpMethod method,
            string path,
            object? body = null)
        {
            using var request = fixture.CreatePlatformAdminRequest(method, path);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            using var response = await fixture.Api.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        }

        var targets = await Admin(HttpMethod.Get, "/api/v1/platform/deployment-targets/");
        var targetId = Text(
            targets.EnumerateArray().Single(target => target.GetProperty("isDefault").GetBoolean()),
            "id");
        var classes = await Admin(
            HttpMethod.Get,
            $"/api/v1/platform/storage/storage-classes?deploymentTargetId={targetId}");
        return await Admin(
            HttpMethod.Post,
            "/api/v1/platform/storage/profiles",
            new
            {
                technicalName = $"disk-{Guid.NewGuid():N}",
                displayName = "Dependency test disk",
                description = "Ephemeral test profile",
                mediaType = "Network",
                performanceTier = "Standard",
                isEnabled = true,
                isDefault = false,
                targetMappings = new[]
                {
                    new
                    {
                        deploymentTargetId = targetId,
                        storageClassName = Text(classes.EnumerateArray().First(), "name"),
                    },
                },
                allowedResourceTypes = new[] { "pole/postgresql", "pole/redis" },
                tenantAccess = new { mode = "SelectedTenants", tenantIds = new[] { fixture.Alpha.DefaultTenantId } },
            });
    }

    private async Task<string> EnsureGitHubAsync(CancellationToken ct)
    {
        var existing = await SendAsync(HttpMethod.Get, "/api/v1/git-provider-connections", null, ct);
        if (existing.GetArrayLength() > 0)
            return Text(existing[0], "id");
        await fixture.ConnectGitHubAsync(fixture.Alpha, ct);
        return Text((await SendAsync(HttpMethod.Get, "/api/v1/git-provider-connections", null, ct))[0], "id");
    }

    private async Task LoginAsync(IPage page)
    {
        await fixture.SignInAsync(page, fixture.Alpha);
        await page.SelectTenantAsync(fixture.Alpha.DefaultTenantId);
    }

    /// <summary>Saves the service with another configuration, as a client of the API does.</summary>
    private async Task UpdateConfigurationAsync(
        string app,
        Action<JsonNode> change,
        CancellationToken ct)
    {
        var current = await SendAsync(HttpMethod.Get, $"/api/v1/web-services/{app}", null, ct);
        var spec = PoleE2EFixture.WebServiceSpecToWrite(current);
        change(spec["config"]!);
        await SendAsync(
            HttpMethod.Put,
            $"/api/v1/web-services/{Text(current, "name")}",
            new
            {
                spec,
                tags = new[] { "e2e" },
                exposure = "Private",
                replicas = 1,
            },
            ct);
    }

    private static async Task ReloadConnectionsAsync(IPage page, string resourceId)
    {
        await page.ReloadAsync();
        await BrowserWorkspaceReadiness.AssertAsync(page, resourceId, "Connections", "Connections");
    }

    private static ILocator Connection(ILocator content, string name) => content
        .GetByRole(AriaRole.List, new LocatorGetByRoleOptions { Name = "Connected resources", Exact = true })
        .Locator("> li")
        .Filter(
            new LocatorFilterOptions
            {
                Has = content.Page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { Name = name, Exact = true }),
            });

    private static ILocator Variables(ILocator connection) => connection.GetByRole(
            AriaRole.List,
            new LocatorGetByRoleOptions { Name = "Variables", Exact = true })
        .GetByRole(AriaRole.Listitem);

    private static ILocator ConnectionForm(ILocator content, string name) => content.GetByRole(
        AriaRole.Form,
        new LocatorGetByRoleOptions { Name = $"Connection to {name}", Exact = true });

    private static Task EditAsync(ILocator content, string name) => Connection(content, name)
        .GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = $"Edit {name}", Exact = true })
        .ClickAsync();

    private static async Task FillVariablesAsync(
        ILocator content,
        string name,
        params (string Value, string Variable)[] variables)
    {
        foreach (var (value, variable) in variables)
            await ConnectionForm(content, name)
                .GetByLabel(value, new LocatorGetByLabelOptions { Exact = true })
                .FillAsync(variable);
    }

    private static async Task NameConnectionAsync(
        ILocator content,
        string resource,
        string name)
    {
        var form = ConnectionForm(content, resource);
        await form.Locator("details summary").ClickAsync();
        await form.GetByLabel("Name of the connection").FillAsync(name);
    }

    /// <summary>Submits the form and waits for the list that follows an accepted connection.</summary>
    private static async Task ConnectAsync(
        IPage page,
        ILocator content,
        string action,
        string name)
    {
        await ConnectionForm(content, name)
            .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = action, Exact = true })
            .ClickAsync();
        await Assertions.Expect(page.GetByText($"{name} is connected"))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        await Assertions.Expect(Connection(content, name)).ToBeVisibleAsync();
    }

    private static async Task DisconnectAsync(
        IPage page,
        ILocator content,
        string name)
    {
        await content.GetByRole(
                AriaRole.Button,
                new LocatorGetByRoleOptions { Name = $"Disconnect {name}", Exact = true })
            .ClickAsync();
        await page.GetByRole(AriaRole.Dialog)
            .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Disconnect", Exact = true })
            .ClickAsync();
        await Assertions.Expect(page.GetByText($"{name} is disconnected from"))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        await Assertions.Expect(Connection(content, name))
            .ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
    }

    private static object Probe() => new
    {
        http = new { path = "/health", port = "8080" },
        initialDelaySeconds = 1,
        periodSeconds = 6,
        timeoutSeconds = 1,
        failureThreshold = 10,
        successThreshold = 1,
    };

    private static string Text(JsonElement value, string name) => value.GetProperty(name).GetString()!;
}
