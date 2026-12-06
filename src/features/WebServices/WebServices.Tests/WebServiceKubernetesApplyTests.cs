// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Kubernetes;
using Pole.Features.WebServices.Domain;
using Pole.Testing.Kubernetes;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.WebServices.Tests;

[Trait("Layer", "Fast")]
[Trait("Feature", "WebServices")]
public sealed class WebServiceKubernetesApplyTests
{
    private const string Namespace = "workloads";

    [Fact]
    public async Task Apply_creates_every_native_resource_with_release_metadata()
    {
        var api = CreateApi();
        using var client = api.CreateClient();
        var service = Subject();

        var outcome = await WebServiceKubernetesResourceManager.ApplyAsync(client, service, Metadata("release-1"));

        Assert.IsType<WebServiceKubernetesApplied>(outcome.Value);
        var configMap = api.Get<V1ConfigMap>(Namespace, service.ConfigMapName)!;
        var deployment = api.Get<V1Deployment>(Namespace, service.DeploymentName)!;
        var nativeService = api.Get<V1Service>(Namespace, service.ServiceName)!;
        var ingress = api.Get<V1Ingress>(Namespace, service.IngressName)!;
        Assert.Equal("Development", configMap.Data["ASPNETCORE_ENVIRONMENT"]);
        Assert.Equal("release-1", deployment.Spec.Template.Metadata.Annotations["pole.server/releaseId"]);
        Assert.Equal(2, deployment.Spec.Replicas);
        Assert.Equal(80, Assert.Single(nativeService.Spec.Ports).Port);
        Assert.Equal("api.example.test", Assert.Single(ingress.Spec.Rules).Host);
        Assert.NotNull(api.Get(
            "monitoring.coreos.com/v1",
            "servicemonitors",
            Namespace,
            service.ServiceMonitorName));
        Assert.Null(api.Get<V2HorizontalPodAutoscaler>(Namespace, service.AutoscalerName));
        foreach (var resource in new IKubernetesObject<V1ObjectMeta>[] { configMap, deployment, nativeService, ingress })
            Assert.Equal(service.PlacementIdentity.ToDictionary(), resource.Metadata.Labels);
    }

    [Fact]
    public async Task Reapply_replaces_resources_in_place_and_keeps_server_owned_service_fields()
    {
        var api = CreateApi();
        using var client = api.CreateClient();
        var service = Subject();
        Assert.IsType<WebServiceKubernetesApplied>(
            (await WebServiceKubernetesResourceManager.ApplyAsync(client, service, Metadata("release-1"))).Value);
        var first = api.Get<V1Deployment>(Namespace, service.DeploymentName)!;
        api.Modify<V1Service>(Namespace, service.ServiceName, native =>
        {
            native.Spec.ClusterIP = "10.43.0.7";
            native.Spec.ClusterIPs = ["10.43.0.7"];
        });
        var before = api.Requests.Count;

        var outcome = await WebServiceKubernetesResourceManager.ApplyAsync(client, service, Metadata("release-2"));

        Assert.IsType<WebServiceKubernetesApplied>(outcome.Value);
        var second = api.Get<V1Deployment>(Namespace, service.DeploymentName)!;
        var nativeService = api.Get<V1Service>(Namespace, service.ServiceName)!;
        Assert.Equal(first.Metadata.Uid, second.Metadata.Uid);
        Assert.Equal("release-2", second.Spec.Template.Metadata.Annotations["pole.server/releaseId"]);
        Assert.Equal("10.43.0.7", nativeService.Spec.ClusterIP);
        Assert.Equal(["10.43.0.7"], nativeService.Spec.ClusterIPs);
        Assert.DoesNotContain(api.Requests.Skip(before), request => request.Verb is "delete" or "deletecollection");
    }

    [Fact]
    public async Task Unreachable_target_fails_without_touching_the_healthy_target_and_a_retry_succeeds()
    {
        var (healthy, other) = (CreateApi(), CreateApi());
        using var healthyClient = healthy.CreateClient();
        using var otherClient = other.CreateClient();
        Assert.IsType<WebServiceKubernetesApplied>(
            (await WebServiceKubernetesResourceManager.ApplyAsync(healthyClient, Subject("target-a"), Metadata("release-1")))
            .Value);
        var before = healthy.Get<V1Deployment>(Namespace, "api")!;
        var healthyRequests = healthy.Requests.Count;
        other.Disconnect(times: 1);

        var failed = await WebServiceKubernetesResourceManager.ApplyAsync(
            otherClient,
            Subject("target-b"),
            Metadata("release-1"));
        var retried = await WebServiceKubernetesResourceManager.ApplyAsync(
            otherClient,
            Subject("target-b"),
            Metadata("release-1"));

        var failure = Assert.IsType<WebServiceKubernetesApplyFailed>(failed.Value);
        Assert.Contains("applying", failure.Message, StringComparison.Ordinal);
        Assert.IsType<WebServiceKubernetesApplied>(retried.Value);
        var retriedDeployment = other.Get<V1Deployment>(Namespace, "api")!;
        Assert.Equal("release-1", retriedDeployment.Spec.Template.Metadata.Annotations["pole.server/releaseId"]);
        Assert.Equal("target-b", retriedDeployment.Metadata.Labels["pole.io/deployment-target-id"]);
        var after = healthy.Get<V1Deployment>(Namespace, "api")!;
        Assert.Equal(healthyRequests, healthy.Requests.Count);
        Assert.Equal(before.Metadata.ResourceVersion, after.Metadata.ResourceVersion);
    }

    private static FakeKubernetesApi CreateApi() => new FakeKubernetesApi()
        .AddNamespace(Namespace)
        .RegisterCustomResource("monitoring.coreos.com", "v1", "servicemonitors", "ServiceMonitor");

    private static WebServiceResourceDeploymentMetadata Metadata(string releaseId) =>
        WebServiceResourceDeploymentMetadata.Create(releaseId, "deployment", "cell", "target", 1, 1, DateTime.UnixEpoch);

    private static WebServiceInKubernetes Subject(string targetId = "target")
    {
        var service = WebServiceFactory.Create(
            "api",
            WebServiceTestData.TenantId,
            "507f1f77bcf86cd799439032",
            "507f1f77bcf86cd799439033",
            WebServiceTestData.CreateSpec().ToDomain(),
            WebServiceExposure.Create(WebServiceExposureMode.Public),
            WebServiceFactory.DefaultOptions);
        return service.ToKubernetes(
            Namespace,
            new ResourceDeploymentIngressConfiguration(
                "nginx-private",
                "pole-private-issuer",
                "example.test",
                ["api.example.test"]),
            WebServiceTestData.ComputeForTarget(targetId),
            2,
            new WorkloadIdentityLabels(
                service.TenantId,
                service.ResourceGroupId,
                service.IsolationScopeId,
                "cell",
                targetId,
                WebServiceResourceDeployment.KubernetesResourceTypeLabel,
                service.Id,
                "deployment"));
    }
}
