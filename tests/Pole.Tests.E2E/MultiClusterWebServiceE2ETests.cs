// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Web;
using k8s;
using k8s.Autorest;
using Microsoft.Playwright;
using Pole.Testing;
using Pole.Tests.E2E.Infrastructure;
using Xunit;
using KubernetesClient = k8s.Kubernetes;

namespace Pole.Tests.E2E;

[Collection(PoleE2ECollection.Name)]
[Trait("Layer", "E2E")]
[Trait("Concern", "MultiCluster")]
[Trait("Feature", "WebServices")]
[Trait("Scope", "FullE2E")]
public sealed class MultiClusterWebServiceE2ETests(
    PoleE2EFixture fixture
)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private readonly TestTimings _timings = new(typeof(MultiClusterWebServiceE2ETests));

    // The journey inventory freezes this name. An installation has one cluster now: the test refuses a second one
    // and isolates a failure between two services on the only cluster, which Pole reaches from outside.
    [Fact]
    public async Task Two_target_reconciliation_isolates_failure_and_retries_only_failed_target()
    {
        using var caseTiming = _timings.Measure("e2e.case");
        using var setupTiming = _timings.Measure("e2e.setup");
        using var testEvidence
            = new TestPhaseJournal(nameof(Two_target_reconciliation_isolates_failure_and_retries_only_failed_target))
                .Activate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var cancellationToken = timeout.Token;
        var secondCluster = fixture.LabState.GetRequiredTarget("workload-a");
        using var client = new KubernetesClient(fixture.LabState.GetRequiredTarget("default").CreateConfiguration());
        var resources = new TestResourceScope("one-cluster WebService E2E", timings: _timings);
        await resources.RunAsync(async () =>
        {
            var targetEnabled = true;
            var serviceNameA = $"multi-a-{Guid.NewGuid():N}"[..24];
            var serviceNameB = $"multi-b-{Guid.NewGuid():N}"[..24];

            var target = await ReadOnlyTargetAsync(cancellationToken);
            var targetId = RequiredString(target, "id");
            Assert.Equal("Kubeconfig", RequiredString(target.GetProperty("connection"), "kind"));
            await AssertSecondClusterIsRefusedAsync(secondCluster, cancellationToken);
            Assert.Equal(targetId, RequiredString(await ReadOnlyTargetAsync(cancellationToken), "id"));

            var namespaceCleanup = resources.CreateConcurrentCleanupGroup("resource-group namespace");
            var resourceGroupId = await resources.CreateAsync(
                "delete one-cluster resource group",
                CreateResourceGroupAsync,
                (id, token) => DeleteTenantResourceAsync($"/api/v1/resource-groups/{id}", token),
                cancellationToken);

            async Task<string> CreateServiceAsync(string name)
            {
                var cleanup = resources.CreateCleanupSequence($"WebService '{name}'");
                var id = await cleanup.CreateAsync(
                    $"delete WebService '{name}'",
                    token => CreateWebServiceAsync(name, resourceGroupId, targetId, token),
                    (created, token) => DeleteTenantResourceAsync($"/api/v1/web-services/{created}", token),
                    cancellationToken);
                cleanup.Defer(
                    $"wait for deletion of WebService '{name}'",
                    token => WaitForNotFoundAsync($"/api/v1/web-services/{id}", token));
                return id;
            }

            var webServiceA = await CreateServiceAsync(serviceNameA);
            var webServiceB = await CreateServiceAsync(serviceNameB);
            var (deploymentNameA, deploymentNameB) = ($"web-{serviceNameA}", $"web-{serviceNameB}");
            foreach (var webServiceId in new[] { webServiceA, webServiceB })
                Assert.Equal(
                    targetId,
                    RequiredString(
                        await WaitForPlacementAsync(webServiceId, IsApplied, cancellationToken),
                        "deploymentTargetId"));
            var namespaceName = await WaitForRuntimeCellAsync(resourceGroupId, targetId, cancellationToken);
            namespaceCleanup.Defer(
                $"wait for namespace '{namespaceName}'",
                token => WaitForNamespaceDeletionAsync(client, namespaceName, token));
            await AssertNamespaceOwnershipAsync(client, namespaceName, cancellationToken);
            await WaitForDeploymentAvailableAsync(client, deploymentNameA, namespaceName, cancellationToken);
            await WaitForDeploymentAvailableAsync(client, deploymentNameB, namespaceName, cancellationToken);

            var initialB = await client.AppsV1.ReadNamespacedDeploymentAsync(deploymentNameB, namespaceName);
            var initialBRelease = RequiredReleaseId(initialB.Metadata.Annotations);
            var healthyBeforeFailurePlacement = await WaitForPlacementAsync(webServiceA, IsApplied, cancellationToken);
            var healthyDesiredGeneration = healthyBeforeFailurePlacement.GetProperty("desiredGeneration").GetInt64();
            var healthyObservedGeneration = healthyBeforeFailurePlacement.GetProperty("observedGeneration").GetInt64();
            var healthyBeforeFailure
                = await client.AppsV1.ReadNamespacedDeploymentAsync(deploymentNameA, namespaceName);
            var healthyRelease = RequiredReleaseId(healthyBeforeFailure.Metadata.Annotations);

            resources.Defer(
                "re-enable the only deployment target",
                async token =>
                {
                    if (!targetEnabled)
                        await SetTargetEnabledAsync(enabled: true, token);
                });
            targetEnabled = false;
            await SetTargetEnabledAsync(enabled: false, cancellationToken);
            await SendAsync(
                fixture.CreateAuthenticatedRequest(
                    HttpMethod.Post,
                    $"/api/v1/web-services/{webServiceB}/redeploy?expectedRevision=1",
                    fixture.Alpha,
                    fixture.Alpha.DefaultTenantId),
                cancellationToken);

            var failedB = await WaitForPlacementAsync(
                webServiceB,
                item => RequiredString(item, "status") == "Failed" &&
                    RequiredString(item, "failureCode") == "DeploymentTargetDisabled",
                cancellationToken);

            string browserEndpoint;
            using (_timings.Measure("e2e.browser.acquire"))
            {
                browserEndpoint = await fixture.GetBrowserEndpointAsync(cancellationToken);
            }

            using var playwright = await Playwright.CreateAsync();
            var browser = await playwright.Chromium.ConnectAsync(
                browserEndpoint,
                new BrowserTypeConnectOptions { ExposeNetwork = "<loopback>" });
            await using var browserDisposal = _timings.MeasureDisposal(browser, "e2e.browser.dispose");
            setupTiming.Dispose();
            using var scenarioTiming = _timings.Measure("e2e.scenario");
            var context = await browser.NewContextAsync(new BrowserNewContextOptions { IgnoreHTTPSErrors = true });
            await using var contextDisposal = _timings.MeasureDisposal(context, "e2e.browser.context.dispose");
            var page = await BrowserEvidence.NewPageAsync(context);
            await fixture.SignInAsync(page, fixture.Alpha);
            await page.SelectTenantAsync(fixture.Alpha.DefaultTenantId);
            await page.GotoAsync(fixture.ConsoleUrl("web-services", webServiceB, "operations"));
            var failedTarget = page.GetByTestId($"operation-row-{RequiredString(failedB, "deploymentId")}");
            await Assertions.Expect(failedTarget).ToHaveCountAsync(1);
            await Assertions.Expect(failedTarget).ToContainTextAsync("DeploymentTargetDisabled");
            Assert.Equal(1, await page.Locator("[data-testid^='operation-row-']:visible").CountAsync());

            await failedTarget.GetByRole(
                    AriaRole.Button,
                    new LocatorGetByRoleOptions { Name = "Retry this apply", Exact = true })
                .ClickAsync();
            var confirmation = page.GetByRole(AriaRole.Dialog);
            await Assertions.Expect(confirmation).ToContainTextAsync(RequiredString(failedB, "deploymentId"));
            await Assertions.Expect(confirmation).ToContainTextAsync(targetId);
            await SetTargetEnabledAsync(enabled: true, cancellationToken);
            targetEnabled = true;
            var retryResponse = await page.RunAndWaitForResponseAsync(
                () => confirmation.GetByRole(
                        AriaRole.Button,
                        new LocatorGetByRoleOptions { Name = "Retry selected operation", Exact = true })
                    .ClickAsync(),
                response => response.Request.Method == "POST" && new Uri(response.Url).AbsolutePath ==
                    $"/api/v1/resource-deployments/{RequiredString(failedB, "deploymentId")}/retry");
            Assert.True(retryResponse.Ok, $"Selected target retry returned HTTP {retryResponse.Status}.");
            var retryQuery = HttpUtility.ParseQueryString(new Uri(retryResponse.Url).Query);
            Assert.Equal(
                failedB.GetProperty("deploymentRevision").GetInt64().ToString(CultureInfo.InvariantCulture),
                retryQuery["expectedRevision"]);
            Assert.Equal("Apply", retryQuery["expectedOperation"]);

            await WaitForPlacementAsync(webServiceB, IsApplied, cancellationToken);
            await WaitForDeploymentAvailableAsync(client, deploymentNameB, namespaceName, cancellationToken);
            var healthyAfterRetry = await client.AppsV1.ReadNamespacedDeploymentAsync(deploymentNameA, namespaceName);
            var retriedB = await client.AppsV1.ReadNamespacedDeploymentAsync(deploymentNameB, namespaceName);

            var healthyAfterRetryPlacement = await WaitForPlacementAsync(webServiceA, IsApplied, cancellationToken);
            Assert.Equal(
                healthyDesiredGeneration,
                healthyAfterRetryPlacement.GetProperty("desiredGeneration").GetInt64());
            Assert.Equal(
                healthyObservedGeneration,
                healthyAfterRetryPlacement.GetProperty("observedGeneration").GetInt64());
            Assert.Equal(healthyRelease, RequiredReleaseId(healthyAfterRetry.Metadata.Annotations));
            Assert.NotEqual(initialBRelease, RequiredReleaseId(retriedB.Metadata.Annotations));
        });
    }

    private async Task AssertNamespaceOwnershipAsync(
        IKubernetes client,
        string namespaceName,
        CancellationToken cancellationToken)
    {
        var namespaceResource = await client.CoreV1.ReadNamespaceAsync(
            namespaceName,
            cancellationToken: cancellationToken);
        Assert.Equal(TestRunIdentity.Owner, namespaceResource.Metadata.Labels[TestRunIdentity.OwnerLabel]);
        Assert.Equal(fixture.Identity.WorktreeId, namespaceResource.Metadata.Labels[TestRunIdentity.WorktreeLabel]);
        Assert.Equal(fixture.Identity.RunId, namespaceResource.Metadata.Labels[TestRunIdentity.RunLabel]);
    }

    private async Task<JsonElement> ReadOnlyTargetAsync(CancellationToken cancellationToken)
    {
        using var request = fixture.CreatePlatformAdminRequest(HttpMethod.Get, "/api/v1/platform/deployment-targets/");
        return Assert.Single((await SendJsonAsync(request, cancellationToken)).EnumerateArray());
    }

    private async Task AssertSecondClusterIsRefusedAsync(
        KubernetesLabTarget cluster,
        CancellationToken cancellationToken)
    {
        using var request = fixture.CreatePlatformAdminRequest(HttpMethod.Post, "/api/v1/platform/deployment-targets/");
        request.Content = JsonContent.Create(
            new
            {
                technicalName = $"e2e-{cluster.Key}",
                displayName = $"E2E {cluster.Key}",
                enabled = true,
                acceptsWorkloads = true,
                workloadConfiguration = new
                {
                    ingress = new
                    {
                        ingressClassName = "traefik",
                        clusterIssuerName = "pole-lab",
                        publicBaseDomain = cluster.PublicBaseDomain,
                    },
                    networkSources = new { entries = new Dictionary<string, object>() },
                    networkDestinations = new { entries = new Dictionary<string, object>() },
                },
                connection = new
                {
                    kind = "Kubeconfig",
                    kubeconfig = await File.ReadAllTextAsync(cluster.KubeconfigPath, cancellationToken),
                    contextName = cluster.Context,
                },
            });
        using var response = await fixture.Api.SendAsync(request, cancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        Assert.Equal("deployment-targets.cluster-already-connected", RequiredString(problem, "code"));
    }

    private async Task SetTargetEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        var target = await ReadOnlyTargetAsync(cancellationToken);
        using var request = fixture.CreatePlatformAdminRequest(
            HttpMethod.Put,
            $"/api/v1/platform/deployment-targets/{RequiredString(target, "id")}");
        request.Content = JsonContent.Create(
            new
            {
                displayName = RequiredString(target, "displayName"),
                enabled,
                acceptsWorkloads = enabled,
                workloadConfiguration = target.GetProperty("workloadConfiguration"),
                revision = target.GetProperty("revision").GetInt64(),
            });
        await SendAsync(request, cancellationToken);
    }

    private async Task<string> CreateResourceGroupAsync(CancellationToken cancellationToken)
    {
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Post,
            "/api/v1/resource-groups/",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        request.Content = JsonContent.Create(
            new
            {
                name = $"multi-{Guid.NewGuid():N}"[..20],
                description = "Aspire one-cluster E2E",
                tags = new[] { "e2e", "one-cluster" },
            });
        return RequiredString(await SendJsonAsync(request, cancellationToken), "id");
    }

    private async Task<string> CreateWebServiceAsync(
        string name,
        string resourceGroupId,
        string deploymentTargetId,
        CancellationToken cancellationToken)
    {
        using var request = fixture.CreateAuthenticatedRequest(
            HttpMethod.Post,
            "/api/v1/web-services/",
            fixture.Alpha,
            fixture.Alpha.DefaultTenantId);
        request.Content = JsonContent.Create(
            new
            {
                name,
                resourceGroupId,
                exposure = "Public",
                spec = new
                {
                    image = new { server = "docker.io", name = "nginxinc/nginx-unprivileged", tag = "1.27.5-alpine" },
                    config = new
                    {
                        environmentVariables = new Dictionary<string, string>(),
                        portMappings = new[]
                            { new { servicePort = 80, targetPort = "8080", protocol = "TCP", name = "http" } },
                    },
                    autoscaling = (object?)null,
                    probes = new { startup = Probe(), liveness = Probe(), readiness = Probe() },
                },
                placement = new
                {
                    isolationScopeId = (string?)null,
                    deploymentTargetId,
                },
                replicas = 1,
                tags = new[] { "e2e", "one-cluster" },
            });
        return RequiredString(await SendJsonAsync(request, cancellationToken), "webServiceId");
    }

    private async Task<JsonElement> WaitForPlacementAsync(
        string webServiceId,
        Func<JsonElement, bool> completed,
        CancellationToken cancellationToken)
    {
        using var timing = _timings.Measure("e2e.readiness.WaitForPlacementsAsync");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = fixture.CreateAuthenticatedRequest(
                HttpMethod.Get,
                $"/api/v1/web-services/{webServiceId}",
                fixture.Alpha,
                fixture.Alpha.DefaultTenantId);
            var json = await SendJsonAsync(request, cancellationToken);
            var placement = json.GetProperty("placement");
            if (completed(placement))
                return placement;
            await Task.Delay(PollInterval, cancellationToken);
        }
    }

    private async Task<string> WaitForRuntimeCellAsync(
        string resourceGroupId,
        string targetId,
        CancellationToken cancellationToken)
    {
        using var timing = _timings.Measure("e2e.readiness.WaitForRuntimeCellAsync");
        while (true)
        {
            using var request = fixture.CreateAuthenticatedRequest(
                HttpMethod.Get,
                $"/api/v1/resource-groups/{resourceGroupId}/runtime-cells",
                fixture.Alpha,
                fixture.Alpha.DefaultTenantId);
            var cells = (await SendJsonAsync(request, cancellationToken)).EnumerateArray().ToList();
            if (cells.Count > 0 && cells.All(item => RequiredString(item, "state") == "ready"))
            {
                // Both services share the group's only namespace.
                var cell = Assert.Single(cells);
                Assert.Equal(targetId, RequiredString(cell, "deploymentTargetId"));
                return RequiredString(cell, "kubernetesNamespace");
            }

            await Task.Delay(PollInterval, cancellationToken);
        }
    }

    private static async Task WaitForDeploymentAvailableAsync(
        KubernetesClient client,
        string name,
        string namespaceName,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var deployment = await client.AppsV1.ReadNamespacedDeploymentAsync(
                    name,
                    namespaceName,
                    cancellationToken: cancellationToken);
                if (deployment.Status.ObservedGeneration >= deployment.Metadata.Generation &&
                    deployment.Status.UpdatedReplicas == deployment.Spec.Replicas &&
                    deployment.Status.ReadyReplicas == deployment.Spec.Replicas &&
                    deployment.Status.AvailableReplicas == deployment.Spec.Replicas &&
                    deployment.Status.Replicas == deployment.Spec.Replicas)
                    return;
            }
            catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
            {
            }

            await Task.Delay(PollInterval, cancellationToken);
        }
    }

    private async Task DeleteTenantResourceAsync(string path, CancellationToken cancellationToken)
    {
        using var timing = _timings.Measure("e2e.cleanup.DeleteTenantResourceAsync");
        await DeleteWithConflictRetryAsync(
            () => fixture.CreateAuthenticatedRequest(
                HttpMethod.Delete,
                path,
                fixture.Alpha,
                fixture.Alpha.DefaultTenantId),
            cancellationToken);
    }

    private async Task DeleteWithConflictRetryAsync(
        Func<HttpRequestMessage> createRequest,
        CancellationToken cancellationToken)
    {
        using var timing = _timings.Measure("e2e.cleanup.DeleteWithConflictRetryAsync");
        while (true)
        {
            using var request = createRequest();
            using var response = await fixture.Api.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
                return;
            if (response.StatusCode != HttpStatusCode.Conflict)
                throw new HttpRequestException(
                    $"Pole API returned {(int)response.StatusCode} for {request.Method} {request.RequestUri}.");

            await Task.Delay(PollInterval, cancellationToken);
        }
    }

    private async Task WaitForNotFoundAsync(string path, CancellationToken cancellationToken)
    {
        using var timing = _timings.Measure("e2e.readiness.WaitForNotFoundAsync");
        while (true)
        {
            using var request = fixture.CreateAuthenticatedRequest(
                HttpMethod.Get,
                path,
                fixture.Alpha,
                fixture.Alpha.DefaultTenantId);
            using var response = await fixture.Api.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return;
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Cleanup GET '{path}' returned {(int)response.StatusCode}.");
            await Task.Delay(PollInterval, cancellationToken);
        }
    }

    private static async Task WaitForNamespaceDeletionAsync(
        KubernetesClient client,
        string namespaceName,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await client.CoreV1.ReadNamespaceAsync(namespaceName, cancellationToken: cancellationToken);
            }
            catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            await Task.Delay(PollInterval, cancellationToken);
        }
    }

    private async Task<JsonElement> SendJsonAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await fixture.Api.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Pole API returned {(int)response.StatusCode} for {request.Method} {request.RequestUri}.");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        return document.RootElement.Clone();
    }

    private async Task SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await fixture.Api.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Pole API returned {(int)response.StatusCode} for {request.Method} {request.RequestUri}.");
    }

    private static bool IsApplied(JsonElement placement) => RequiredString(placement, "status") == "Applied" &&
        placement.GetProperty("observedGeneration").GetInt64() >= placement.GetProperty("desiredGeneration").GetInt64();

    private static string RequiredReleaseId(IDictionary<string, string>? annotations) =>
        annotations is not null && annotations.TryGetValue("vpole.cloud/release-id", out var releaseId)
            ? releaseId
            : throw new InvalidOperationException("WebService Deployment has no Pole release annotation.");

    private static string RequiredString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(property.GetString())
            ? property.GetString()!
            : throw new InvalidOperationException($"Pole response is missing non-empty '{name}'.");

    private static object Probe() => new
    {
        path = "/",
        port = "8080",
        initialDelaySeconds = 0,
        periodSeconds = 5,
        timeoutSeconds = 3,
        failureThreshold = 3,
        successThreshold = 1,
    };
}
