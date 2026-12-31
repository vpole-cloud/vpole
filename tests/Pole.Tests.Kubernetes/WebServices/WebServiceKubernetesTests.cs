// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Shared.Models;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Kubernetes;
using Pole.Features.WebServices.Domain;
using Pole.Testing;
using Pole.Tests.Kubernetes.Infrastructure;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Kubernetes.WebServices;

[Trait("Layer", "Kubernetes")]
[Trait("Concern", "Feature")]
[Trait("Scope", "SingleCluster")]
[Trait("Feature", "WebServices")]
public sealed class WebServiceKubernetesTests(
    KubernetesClusterFixture fixture
) : KubernetesIntegrationTestBase(fixture)
{
    private const string WebServiceId = "507f1f77bcf86cd799439022";
    private const string ResourceGroupId = "507f1f77bcf86cd799439023";
    private const string IsolationScopeId = "507f1f77bcf86cd799439024";

    [KubernetesFact]
    public async Task Lifecycle_creates_a_reachable_web_service_and_deletes_its_resources()
    {
        var webService = BuildTestWebService();
        var deploymentName = WebServiceInKubernetes.BuildDeploymentName(webService.Name);

        await WebServiceKubernetesResourceManager.CreateAsync(Kubernetes, ToKubernetes(webService));

        var configMap = await Kubernetes.CoreV1.ReadNamespacedConfigMapAsync(
            WebServiceInKubernetes.BuildConfigMapName(webService.Name),
            NamespaceName);
        var deployment = await Kubernetes.AppsV1.ReadNamespacedDeploymentAsync(deploymentName, NamespaceName);
        var service = await Kubernetes.CoreV1.ReadNamespacedServiceAsync(
            WebServiceInKubernetes.BuildServiceName(webService.Name),
            NamespaceName);
        var ingress = await Kubernetes.NetworkingV1.ReadNamespacedIngressAsync(
            WebServiceInKubernetes.BuildIngressName(webService.Name),
            NamespaceName);

        await WaitForDeploymentAvailableAsync(deploymentName);
        using var httpResponse = await WaitForIngressHttpResponseAsync(ingress);

        Assert.Equal("Development", configMap.Data["ASPNETCORE_ENVIRONMENT"]);
        Assert.Equal(1, deployment.Spec.Replicas);
        Assert.Equal(
            "docker.io/nginxinc/nginx-unprivileged:1.27.5-alpine",
            deployment.Spec.Template.Spec.Containers.Single().Image);
        Assert.Equal(80, service.Spec.Ports.Single().Port);
        Assert.Equal(BuildIngressHost(), ingress.Spec.Rules.Single().Host);
        Assert.Equal(HttpStatusCode.OK, httpResponse.StatusCode);
        Assert.Contains("nginx", await httpResponse.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        var certificate = await WaitForTlsSecretAsync(WebServiceInKubernetes.BuildTlsSecretName(webService.Name));

        var deletion = await WebServiceKubernetesResourceManager.DeleteAsync(
            Kubernetes,
            new WebServiceKubernetesCleanup(
                webService.Name,
                NamespaceName,
                ToKubernetes(webService).PlacementIdentity));

        // A real cert-manager proves that its Secret is recognized as ours. It may write a new one until its
        // Certificate is gone, so only the checked Secret has to disappear.
        Assert.IsType<WebServiceKubernetesDeleted>(deletion.Value);
        Assert.DoesNotContain(
            (await Kubernetes.CoreV1.ListNamespacedSecretAsync(NamespaceName)).Items,
            secret => secret.Metadata.Uid == certificate.Metadata.Uid);

        await Task.WhenAll(
            AssertResourceDeletedAsync(() => Kubernetes.CoreV1.ReadNamespacedConfigMapAsync(
                WebServiceInKubernetes.BuildConfigMapName(webService.Name),
                NamespaceName)),
            AssertResourceDeletedAsync(() =>
                Kubernetes.AppsV1.ReadNamespacedDeploymentAsync(deploymentName, NamespaceName)),
            AssertResourceDeletedAsync(() => Kubernetes.CoreV1.ReadNamespacedServiceAsync(
                WebServiceInKubernetes.BuildServiceName(webService.Name),
                NamespaceName)),
            AssertResourceDeletedAsync(() => Kubernetes.NetworkingV1.ReadNamespacedIngressAsync(
                WebServiceInKubernetes.BuildIngressName(webService.Name),
                NamespaceName)));
    }

    [KubernetesFact]
    public async Task Non_root_image_listens_on_port_80_without_an_api_token()
    {
        var webService = BuildTestWebService(
            new ImageInfo("mcr.microsoft.com", "dotnet/samples", "aspnetapp-10.0", SecretName: null),
            port: "80",
            new Dictionary<string, string> { ["ASPNETCORE_HTTP_PORTS"] = "80" });

        await WebServiceKubernetesResourceManager.CreateAsync(Kubernetes, ToKubernetes(webService));
        await WaitForDeploymentAvailableAsync(
            WebServiceInKubernetes.BuildDeploymentName(webService.Name),
            timeoutSeconds: 180);

        var pod = Assert.Single((await Kubernetes.CoreV1.ListNamespacedPodAsync(NamespaceName)).Items);
        Assert.DoesNotContain(
            pod.Spec.Volumes ?? [],
            volume => volume.Projected?.Sources.Any(source => source.ServiceAccountToken is not null) == true);
    }

    /// <summary>
    ///     The API server fills defaults into the Deployment and its ReplicaSet. Only a real one proves that their
    ///     templates still compare as equal, and that the pods can be told apart by the release they run.
    /// </summary>
    [KubernetesFact]
    public async Task Pods_survive_a_hostname_change_and_are_replaced_by_a_new_configuration_hash()
    {
        var manifest = ToKubernetes(BuildTestWebService()) with { ConfigurationHash = "first" };
        await ApplyAsync(manifest, generation: 1);
        var original = await WaitForCurrentPodAsync(manifest, generation: 1);

        var renamed = manifest with
        {
            IngressConfiguration = ResourceDeploymentIngressConfiguration.Create(
                "traefik",
                "pole-lab",
                Target.PublicBaseDomain,
                [BuildIngressHost(), $"second-{BuildIngressHost()}"]),
        };
        await ApplyAsync(renamed, generation: 2);
        var afterHostname = await WaitForCurrentPodAsync(renamed, generation: 2);
        var ingress = await Kubernetes.NetworkingV1.ReadNamespacedIngressAsync(renamed.IngressName, NamespaceName);
        await ApplyAsync(renamed with { ConfigurationHash = "second" }, generation: 3);
        var afterValue = await WaitForCurrentPodAsync(renamed, generation: 3);

        Assert.Equal(2, ingress.Spec.Rules.Count);
        Assert.Equal(original, afterHostname);
        Assert.NotEqual(original, afterValue);
    }

    private async Task ApplyAsync(WebServiceInKubernetes manifest, long generation) =>
        Assert.IsType<WebServiceKubernetesApplied>(
            (await WebServiceKubernetesResourceManager.ApplyAsync(
                Kubernetes,
                manifest,
                WebServiceResourceDeploymentMetadata.Create(
                    $"release-{generation}",
                    generation,
                    generation,
                    DateTime.UtcNow))).Value);

    /// <summary>Waits until Pole reports the generation as ready and returns the UID of its current pod.</summary>
    private async Task<string> WaitForCurrentPodAsync(
        WebServiceInKubernetes manifest,
        long generation,
        int timeoutSeconds = 120)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            var observed = Assert.IsType<ObservedWorkload>(
                await KubernetesWorkloadObservation.DeploymentAsync(
                    Kubernetes,
                    manifest.DeploymentName,
                    NamespaceName,
                    manifest.PlacementIdentity,
                    generation,
                    CancellationToken.None));
            // Kubernetes copies the release to the ReplicaSet a moment after it accepts the Deployment.
            var release = $"release-{generation}";
            Assert.All(
                observed.Pods.Where(pod => !pod.CurrentGeneration),
                pod => Assert.Equal($"release-{generation - 1}", pod.ReleaseId));
            if (observed.Ready && observed.Pods.Any(pod => pod.CurrentGeneration && pod.ReleaseId == release))
            {
                // A replaced pod stays in the list while it terminates.
                var current = Assert.Single(observed.Pods, pod => pod.CurrentGeneration);
                return (await Kubernetes.CoreV1.ReadNamespacedPodAsync(current.Name, NamespaceName)).Metadata.Uid;
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw await CreateTimeoutExceptionAsync($"Generation {generation} was not reported as ready.");
    }

    [KubernetesFact]
    public Task Root_image_does_not_start_and_reports_a_fixed_reason() => AssertImageRejectedAsync(
        new ImageInfo("docker.io", "library/nginx", "1.27.5-alpine", SecretName: null),
        KubernetesWorkloadObservation.ImageRunsAsRoot);

    [KubernetesFact]
    public Task Image_with_a_named_user_does_not_start_and_reports_a_fixed_reason() => AssertImageRejectedAsync(
        new ImageInfo("docker.io", "curlimages/curl", "8.10.1", SecretName: null),
        KubernetesWorkloadObservation.ImageUserNotNumeric);

    /// <summary>Kubelet reports the cause only as text, so its real wording must be checked here.</summary>
    private async Task AssertImageRejectedAsync(ImageInfo image, string expectedReason)
    {
        var webService = BuildTestWebService(image);
        var manifest = ToKubernetes(webService);
        await WebServiceKubernetesResourceManager.CreateAsync(Kubernetes, manifest);
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(120))
        {
            var observed = Assert.IsType<ObservedWorkload>(
                await KubernetesWorkloadObservation.DeploymentAsync(
                    Kubernetes,
                    manifest.DeploymentName,
                    NamespaceName,
                    manifest.PlacementIdentity,
                    generation: 1,
                    CancellationToken.None));
            Assert.False(observed.Ready);
            if (observed.Pods.Any(pod => pod.Reasons.Contains(expectedReason)) &&
                observed.Events.Any(item => item.Reason == expectedReason))
                return;

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw await CreateTimeoutExceptionAsync($"The rejected image was not reported as '{expectedReason}'.");
    }

    /// <summary>
    ///     The same image does not start in the test above. Kubernetes replaces parts of a command, and in a probe in
    ///     another way, so only a real container shows that both get the text that was written. The variables come from the
    ///     ConfigMap, where Kubernetes replaces nothing.
    /// </summary>
    [KubernetesFact]
    public async Task Image_with_a_named_user_runs_two_services_with_a_user_and_commands_that_arrive_as_written()
    {
        const string written = "$$ $(MODE) $(date) 5$";
        const string compare = "[ \"$1\" = \"$WRITTEN\" ]";
        const string keepRunning = "exec sleep 3600";
        var original = BuildTestWebService(
            new ImageInfo("docker.io", "curlimages/curl", "8.10.1", SecretName: null),
            environment: new Dictionary<string, string> { ["WRITTEN"] = written, ["MODE"] = "replaced" });
        var worker = original with
        {
            Spec = original.Spec with
            {
                UserId = 100,
                Command = new ProcessArguments(["sh", "-c", $"{compare} && {keepRunning}", "sh"]),
                Args = new ProcessArguments([written]),
            },
        };
        var other = worker with
        {
            Id = "507f1f77bcf86cd799439025",
            Name = "web-other-command",
            Spec = worker.Spec with
            {
                Command = new ProcessArguments(["sleep"]), Args = new ProcessArguments(["3600"])
            },
        };
        var check = new CommandProbe(new ProcessArguments(["sh", "-c", compare, "sh", written]));
        var probes = new ProbeSpec(null, null, new ProbeConfig(check, 0, 2, 5, 3, 1));

        foreach (var service in new[] { worker, other })
        {
            var manifest = Worker(service, probes);
            await ApplyAsync(manifest, generation: 1);
            // The first start also pulls the image.
            await WaitForDeploymentAvailableAsync(manifest.DeploymentName, timeoutSeconds: 180);
        }
    }

    /// <summary>
    ///     A real API server refuses a Service without ports, and only real controllers wait for minReadySeconds. The third
    ///     version ends right after its start, so without that wait it would replace the running one.
    /// </summary>
    [KubernetesFact]
    public async Task Worker_runs_without_a_Service_and_a_version_that_ends_does_not_replace_it()
    {
        var image = new ImageInfo("mcr.microsoft.com", "dotnet/samples", "aspnetapp-10.0", SecretName: null);
        var worker = Worker(BuildTestWebService(image), new ProbeSpec(null, null, null));
        await ApplyAsync(
            WithMetrics(worker, new WebServiceMetrics(9464, WebServiceMetrics.DefaultPath)),
            generation: 1);
        // The first start also pulls the image.
        await WaitForCurrentPodAsync(worker, generation: 1, timeoutSeconds: 180);
        var metrics = await Kubernetes.CoreV1.ReadNamespacedServiceAsync(worker.ServiceName, NamespaceName);
        Assert.Equal(9464, Assert.Single(metrics.Spec.Ports).Port);

        await ApplyAsync(worker, generation: 2);
        var running = await WaitForCurrentPodAsync(worker, generation: 2);
        await AssertResourceDeletedAsync(() =>
            Kubernetes.CoreV1.ReadNamespacedServiceAsync(worker.ServiceName, NamespaceName));

        var ends = Worker(
            BuildTestWebService(
                image,
                environment: new Dictionary<string, string> { ["ASPNETCORE_URLS"] = "not-an-address" }),
            new ProbeSpec(null, null, null));
        await ApplyAsync(ends with { ConfigurationHash = "ends" }, generation: 3);
        await WaitForRestartAsync(except: running);

        Assert.Contains(
            (await Kubernetes.CoreV1.ListNamespacedPodAsync(NamespaceName)).Items,
            pod => pod.Metadata.Uid == running && pod.Metadata.DeletionTimestamp is null);
        var observed = Assert.IsType<ObservedWorkload>(
            await KubernetesWorkloadObservation.DeploymentAsync(
                Kubernetes,
                worker.DeploymentName,
                NamespaceName,
                worker.PlacementIdentity,
                generation: 3,
                CancellationToken.None));
        Assert.False(observed.Ready);
    }

    [KubernetesFact]
    public async Task Pod_is_ready_only_while_its_connection_or_command_succeeds()
    {
        var silent = WithReadiness(new TcpProbe("9999"));
        await ApplyAsync(silent, generation: 1);
        await WaitForFailedReadinessAsync();
        var waiting = Assert.IsType<ObservedWorkload>(
            await KubernetesWorkloadObservation.DeploymentAsync(
                Kubernetes,
                silent.DeploymentName,
                NamespaceName,
                silent.PlacementIdentity,
                generation: 1,
                CancellationToken.None));
        Assert.False(waiting.Ready);

        var listening = WithReadiness(new TcpProbe("8080"));
        await ApplyAsync(listening, generation: 2);
        await WaitForCurrentPodAsync(listening, generation: 2);
        await WaitForSinglePodAsync();

        var command = WithReadiness(new CommandProbe(new ProcessArguments(["test", "-f", "/etc/nginx/nginx.conf"])));
        await ApplyAsync(command, generation: 3);
        await WaitForCurrentPodAsync(command, generation: 3);

        WebServiceInKubernetes WithReadiness(ProbeAction action)
        {
            var webService = BuildTestWebService();
            return ToKubernetes(
                webService with
                {
                    Spec = webService.Spec with
                    {
                        Probes = new ProbeSpec(null, null, new ProbeConfig(action, 0, 1, 2, 3, 1)),
                    },
                });
        }
    }

    /// <summary>A replaced pod stays in the list while it terminates, and then has the release before the last one.</summary>
    private async Task WaitForSinglePodAsync()
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(120))
        {
            if ((await Kubernetes.CoreV1.ListNamespacedPodAsync(NamespaceName)).Items.Count == 1)
                return;

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw await CreateTimeoutExceptionAsync("The replaced pod did not go away.");
    }

    /// <summary>Kubelet reports a failed check as an event, so the pod is not merely still starting.</summary>
    private async Task WaitForFailedReadinessAsync()
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(120))
        {
            var events = await Kubernetes.CoreV1.ListNamespacedEventAsync(NamespaceName);
            if (events.Items.Any(item => item.Reason == "Unhealthy" &&
                    item.Message?.StartsWith("Readiness probe failed", StringComparison.Ordinal) == true))
                return;

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw await CreateTimeoutExceptionAsync("The readiness check of a silent port did not fail.");
    }

    private WebServiceInKubernetes Worker(WebService webService, ProbeSpec probes) => ToKubernetes(
        webService with
        {
            Exposure = WebServiceExposure.Create(WebServiceExposureMode.Private),
            Spec = webService.Spec with
            {
                Probes = probes,
                Config = webService.Spec.Config with { PortMappings = [] },
            },
        });

    private static WebServiceInKubernetes WithMetrics(WebServiceInKubernetes manifest, WebServiceMetrics metrics) =>
        manifest with
        {
            WebService = manifest.WebService with { Spec = manifest.WebService.Spec with { Metrics = metrics } },
        };

    private async Task WaitForRestartAsync(string except)
    {
        // The pod can start on a node that has to pull the image first.
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(180))
        {
            var pods = await Kubernetes.CoreV1.ListNamespacedPodAsync(NamespaceName);
            if (pods.Items.Any(pod => pod.Metadata.Uid != except &&
                    pod.Status.ContainerStatuses?.Any(container => container.RestartCount > 0) == true))
                return;

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw await CreateTimeoutExceptionAsync("The version that ends at its start was not restarted.");
    }

    private WebService BuildTestWebService() => BuildTestWebService(
        new ImageInfo("docker.io", "nginxinc/nginx-unprivileged", "1.27.5-alpine", SecretName: null));

    private WebService BuildTestWebService(
        ImageInfo image,
        string port = "8080",
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var spec = WebServiceKubernetesTestData.Spec() with
        {
            Image = image,
            Config = new WebServiceConfig
            {
                EnvironmentVariables = (environment ?? new Dictionary<string, string>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Development",
                }).ToImmutableDictionary(),
                PortMappings = [new PortMapping(80, port, "TCP", "http")],
                ConnectionEnvironmentReferences = ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty,
                SecretEnvironmentReferences = ImmutableDictionary<string, SecretEnvironmentReference>.Empty,
            },
            Probes = new ProbeSpec(
                Startup: new ProbeConfig(new HttpProbe("/", port), 10, 10, 5, 3, 1),
                Liveness: new ProbeConfig(new HttpProbe("/", port), 10, 10, 5, 3, 1),
                Readiness: new ProbeConfig(new HttpProbe("/", port), 10, 10, 5, 3, 1)),
        };

        var options = WebServiceFactory.DefaultOptions with
        {
            Id = WebServiceId,
        };

        return WebServiceFactory.Create(
            name: "web-integration",
            tenantId: TestPlatformDefaults.TenantId,
            resourceGroupId: ResourceGroupId,
            isolationScopeId: IsolationScopeId,
            spec: spec,
            exposure: WebServiceExposure.Create(WebServiceExposureMode.Public),
            options: options);
    }

    private string BuildIngressHost() => $"web-{NamespaceName}.{Target.PublicBaseDomain}";

    private WebServiceInKubernetes ToKubernetes(WebService webService) => webService.ToKubernetes(
        NamespaceName,
        webService.Exposure.Mode is WebServiceExposureMode.Private
            ? null
            : ResourceDeploymentIngressConfiguration.Create(
                "traefik",
                "pole-lab",
                Target.PublicBaseDomain,
                [BuildIngressHost()]),
        KubernetesComputeTestData.ContractCompute("507f1f77bcf86cd799439020"),
        fixedReplicas: 1,
        new WorkloadIdentityLabels(
            webService.TenantId,
            webService.ResourceGroupId,
            IsolationScopeId,
            "cell-44",
            "target-44",
            "WebService",
            webService.Id,
            "deployment-44"));

    private async Task WaitForDeploymentAvailableAsync(string deploymentName, int timeoutSeconds = 60)
    {
        // Use monotonic elapsed time instead of a wall-clock deadline.
        var elapsed = Stopwatch.StartNew();

        while (elapsed.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            var deployment = await Kubernetes.AppsV1.ReadNamespacedDeploymentStatusAsync(deploymentName, NamespaceName);
            if (deployment.Status.AvailableReplicas >= 1)
                return;

            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        throw await CreateTimeoutExceptionAsync(
            $"Deployment '{deploymentName}' did not become available in namespace '{NamespaceName}'.");
    }

    private async Task<V1Secret> WaitForTlsSecretAsync(string name)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(120))
        {
            var secrets = await Kubernetes.CoreV1.ListNamespacedSecretAsync(NamespaceName);
            if (secrets.Items.SingleOrDefault(secret => secret.Metadata.Name == name) is { } issued)
                return issued;

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw await CreateTimeoutExceptionAsync($"cert-manager did not issue the Secret '{name}'.");
    }

    private async Task<HttpResponseMessage> WaitForIngressHttpResponseAsync(V1Ingress ingress, int timeoutSeconds = 90)
    {
        var host = ingress.Spec.Rules.Single().Host;
        var baseUri = Target.Ingress.HttpBaseUri;
        // Use monotonic elapsed time instead of a wall-clock deadline.
        var elapsed = Stopwatch.StartNew();
        Exception? lastError = null;

        using var httpClient = new HttpClient(CreateIngressHttpHandler())
        {
            BaseAddress = baseUri,
            Timeout = TimeSpan.FromSeconds(10),
        };

        while (elapsed.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/");
            request.Headers.Host = host;
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));

            try
            {
                var response = await httpClient.SendAsync(request);
                if (response.IsSuccessStatusCode)
                    return response;

                lastError = new HttpRequestException($"Ingress returned status code {(int)response.StatusCode}.");
                response.Dispose();
            }
            catch (Exception ex)
            {
                lastError = ex;
            }

            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        throw await CreateTimeoutExceptionAsync(
            $"Ingress for host '{host}' did not return a successful response via '{baseUri}' in namespace '{NamespaceName}'.",
            lastError);
    }

    private static HttpMessageHandler CreateIngressHttpHandler() => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
    };

    private static async Task AssertResourceDeletedAsync<T>(Func<Task<T>> readCall, int timeoutSeconds = 30)
    {
        // Use monotonic elapsed time instead of a wall-clock deadline.
        var elapsed = Stopwatch.StartNew();

        while (elapsed.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            try
            {
                await readCall();
            }
            catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw new TimeoutException("Resource was not deleted before the timeout elapsed.");
    }
}
