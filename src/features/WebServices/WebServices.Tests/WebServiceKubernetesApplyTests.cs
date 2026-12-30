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
        Assert.Equal("release-1", deployment.Metadata.Annotations["vpole.cloud/release-id"]);
        Assert.Equal(2, deployment.Spec.Replicas);
        Assert.Equal(80, Assert.Single(nativeService.Spec.Ports).Port);
        Assert.Equal("api.example.test", Assert.Single(ingress.Spec.Rules).Host);
        Assert.Null(api.Get<V2HorizontalPodAutoscaler>(Namespace, service.AutoscalerName));
        foreach (var resource in new IKubernetesObject<V1ObjectMeta>[]
                     { configMap, deployment, nativeService, ingress })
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
        api.Modify<V1Service>(
            Namespace,
            service.ServiceName,
            native =>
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
        Assert.Equal("release-2", second.Metadata.Annotations["vpole.cloud/release-id"]);
        Assert.Equal("10.43.0.7", nativeService.Spec.ClusterIP);
        Assert.Equal(["10.43.0.7"], nativeService.Spec.ClusterIPs);
        Assert.DoesNotContain(api.Requests.Skip(before), request => request.Verb is "delete" or "deletecollection");
    }

    /// <summary>The cluster refuses a Service without ports, so nothing is left of it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removing_the_metrics_setting_removes_its_path_and_port_from_the_Service(bool hasPortMappings)
    {
        var api = CreateApi();
        using var client = api.CreateClient();
        var subject = Subject();
        var spec = subject.WebService.Spec;
        var with = WithMetrics(new WebServiceMetrics(9464, WebServiceMetrics.DefaultPath));
        Assert.IsType<WebServiceKubernetesApplied>(
            (await WebServiceKubernetesResourceManager.ApplyAsync(client, with, Metadata("release-1"))).Value);
        var before = api.Get<V1Service>(Namespace, with.ServiceName)!;
        Assert.Equal(WebServiceMetrics.DefaultPath, before.Metadata.Annotations[PoleMetadataKeys.MetricsPath]);
        Assert.Equal(hasPortMappings ? 80 : 9464, Assert.Single(before.Spec.Ports).Port);

        Assert.IsType<WebServiceKubernetesApplied>(
            (await WebServiceKubernetesResourceManager.ApplyAsync(client, WithMetrics(null), Metadata("release-2")))
            .Value);

        var after = api.Get<V1Service>(Namespace, with.ServiceName);
        Assert.Equal(hasPortMappings, after is not null);
        Assert.DoesNotContain(PoleMetadataKeys.MetricsPath, after?.Metadata.Annotations?.Keys ?? []);
        Assert.Equal(hasPortMappings ? [80] : [], (after?.Spec.Ports ?? []).Select(port => port.Port));
        return;

        WebServiceInKubernetes WithMetrics(WebServiceMetrics? metrics)
        {
            // Only a private service may have no port mappings.
            return subject with
            {
                IngressConfiguration = hasPortMappings ? subject.IngressConfiguration : null,
                WebService = subject.WebService with
                {
                    Exposure = hasPortMappings
                        ? subject.WebService.Exposure
                        : WebServiceExposure.Create(WebServiceExposureMode.Private),
                    Spec = spec with
                    {
                        Metrics = metrics,
                        Config = hasPortMappings ? spec.Config : spec.Config with { PortMappings = [] },
                    },
                },
            };
        }
    }

    [Fact]
    public async Task Unreachable_target_fails_without_touching_the_healthy_target_and_a_retry_succeeds()
    {
        var (healthy, other) = (CreateApi(), CreateApi());
        using var healthyClient = healthy.CreateClient();
        using var otherClient = other.CreateClient();
        Assert.IsType<WebServiceKubernetesApplied>(
            (await WebServiceKubernetesResourceManager.ApplyAsync(
                healthyClient,
                Subject("target-a"),
                Metadata("release-1"))).Value);
        var before = healthy.Get<V1Deployment>(Namespace, "web-api")!;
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
        var retriedDeployment = other.Get<V1Deployment>(Namespace, "web-api")!;
        Assert.Equal("release-1", retriedDeployment.Metadata.Annotations["vpole.cloud/release-id"]);
        Assert.Equal("target-b", retriedDeployment.Metadata.Labels["vpole.cloud/deployment-target-id"]);
        var after = healthy.Get<V1Deployment>(Namespace, "web-api")!;
        Assert.Equal(healthyRequests, healthy.Requests.Count);
        Assert.Equal(before.Metadata.ResourceVersion, after.Metadata.ResourceVersion);
    }

    [Theory]
    [InlineData("ConfigMap")]
    [InlineData("Deployment")]
    [InlineData("Service")]
    public async Task Apply_leaves_an_object_of_another_owner_unchanged(string kind)
    {
        var api = CreateApi();
        using var client = api.CreateClient();
        var service = Subject();
        await WebServiceKubernetesResourceManager.ApplyAsync(client, service, Metadata("release-1"));
        var foreign = Disown(api, service, kind);

        var outcome = await WebServiceKubernetesResourceManager.ApplyAsync(client, service, Metadata("release-2"));

        var rejected = Assert.IsType<WebServiceKubernetesApplyRejected>(outcome.Value);
        Assert.Equal("KubernetesOwnershipConflict", rejected.FailureCode);
        Assert.Contains(kind, rejected.Message, StringComparison.Ordinal);
        AssertUnchanged(foreign, Read(api, service, kind));
    }

    /// <summary>A worker needs no Service, so the one of somebody else is not its problem.</summary>
    [Fact]
    public async Task Service_without_ports_starts_beside_a_Service_of_another_owner()
    {
        var api = CreateApi();
        using var client = api.CreateClient();
        var service = Subject();
        await WebServiceKubernetesResourceManager.ApplyAsync(client, service, Metadata("release-1"));
        var foreign = Disown(api, service, "Service");
        var spec = service.WebService.Spec;
        var worker = service with
        {
            IngressConfiguration = null,
            WebService = service.WebService with
            {
                Exposure = WebServiceExposure.Create(WebServiceExposureMode.Private),
                Spec = spec with { Config = spec.Config with { PortMappings = [] } },
            },
        };

        var outcome = await WebServiceKubernetesResourceManager.ApplyAsync(client, worker, Metadata("release-2"));

        Assert.IsType<WebServiceKubernetesApplied>(outcome.Value);
        AssertUnchanged(foreign, Read(api, service, "Service"));
    }

    [Theory]
    [InlineData("HorizontalPodAutoscaler")]
    [InlineData("Ingress")]
    [InlineData("Service")]
    [InlineData("Deployment")]
    [InlineData("ConfigMap")]
    [InlineData("Secret")]
    public async Task Delete_removes_its_own_objects_and_leaves_one_of_another_owner(string kind)
    {
        var api = CreateApi();
        using var client = api.CreateClient();
        var service = await ApplyEveryObjectAsync(api, client);
        var foreign = Disown(api, service, kind);

        var outcome = await DeleteAsync(client, service);

        var conflict = Assert.IsType<WebServiceKubernetesOwnershipConflict>(outcome.Value);
        Assert.Contains(kind, conflict.Message, StringComparison.Ordinal);
        AssertUnchanged(foreign, Read(api, service, kind));
        Assert.All(Kinds.Where(other => other != kind), other => Assert.Null(Read(api, service, other)));
    }

    [Fact]
    public async Task Delete_removes_every_object_and_tolerates_missing_ones()
    {
        var api = CreateApi();
        using var client = api.CreateClient();
        var service = await ApplyEveryObjectAsync(api, client);

        Assert.IsType<WebServiceKubernetesDeleted>((await DeleteAsync(client, service)).Value);
        Assert.IsType<WebServiceKubernetesDeleted>((await DeleteAsync(client, service)).Value);

        Assert.All(Kinds, kind => Assert.Null(Read(api, service, kind)));
    }

    [Fact]
    public async Task Delete_checks_an_object_again_that_changed_after_the_check()
    {
        var api = CreateApi();
        using var client = api.CreateClient();
        var service = await ApplyEveryObjectAsync(api, client);
        var gate = api.Gate(request => request.Is("delete", "deployments", service.DeploymentName));

        var deletion = DeleteAsync(client, service);
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        api.Modify<V1Deployment>(
            Namespace,
            service.DeploymentName,
            item => item.Metadata.Annotations["changed"] = "by a controller");
        gate.Release();

        Assert.IsType<WebServiceKubernetesDeleted>((await deletion).Value);
        Assert.Null(Read(api, service, "Deployment"));
    }

    [Fact]
    public async Task Delete_keeps_an_object_that_another_owner_created_after_the_check()
    {
        var api = CreateApi();
        using var client = api.CreateClient();
        var service = await ApplyEveryObjectAsync(api, client);
        var gate = api.Gate(request => request.Is("delete", "configmaps", service.ConfigMapName));

        var deletion = DeleteAsync(client, service);
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        api.Delete<V1ConfigMap>(Namespace, service.ConfigMapName);
        var foreign = api.Seed(
            new V1ConfigMap
            {
                Metadata = new V1ObjectMeta { Name = service.ConfigMapName, NamespaceProperty = Namespace },
            });
        gate.Release();

        Assert.IsType<WebServiceKubernetesOwnershipConflict>((await deletion).Value);
        AssertUnchanged(foreign, Read(api, service, "ConfigMap"));
    }

    [Fact]
    public async Task Same_name_is_applied_again_once_the_objects_of_the_deleted_service_are_gone()
    {
        var api = CreateApi();
        using var client = api.CreateClient();
        var deleted = Subject();
        await WebServiceKubernetesResourceManager.ApplyAsync(client, deleted, Metadata("release-1"));
        var successor = deleted with
        {
            PlacementIdentity = deleted.PlacementIdentity with
            {
                ResourceId = "successor",
                ResourceDeploymentId = "successor",
            },
        };

        var blocked = await WebServiceKubernetesResourceManager.ApplyAsync(client, successor, Metadata("release-1"));
        await DeleteAsync(client, deleted);
        var applied = await WebServiceKubernetesResourceManager.ApplyAsync(client, successor, Metadata("release-1"));

        Assert.IsType<WebServiceKubernetesApplyRejected>(blocked.Value);
        Assert.IsType<WebServiceKubernetesApplied>(applied.Value);
    }

    private static readonly string[] Kinds =
        ["HorizontalPodAutoscaler", "Ingress", "Service", "Deployment", "ConfigMap", "Secret"];

    /// <summary>Also creates the TLS Secret as cert-manager writes it: with its certificate name and no vPole label.</summary>
    private static async Task<WebServiceInKubernetes> ApplyEveryObjectAsync(FakeKubernetesApi api, IKubernetes client)
    {
        var service = Subject();
        service = service with
        {
            WebService = service.WebService with
            {
                Spec = service.WebService.Spec with
                {
                    Autoscaling = new AutoscalingSpec(2, 4, new AutoscalingMetric("cpu", 80)),
                },
            },
        };
        Assert.IsType<WebServiceKubernetesApplied>(
            (await WebServiceKubernetesResourceManager.ApplyAsync(client, service, Metadata("release-1"))).Value);
        api.Seed(
            new V1Secret
            {
                Metadata = new V1ObjectMeta
                {
                    Name = service.TlsSecretName,
                    NamespaceProperty = Namespace,
                    Annotations = new Dictionary<string, string>
                    {
                        ["cert-manager.io/certificate-name"] = service.TlsSecretName,
                    },
                },
                Type = "kubernetes.io/tls",
            });
        return service;
    }

    private static Task<WebServiceKubernetesDeleteOutcome> DeleteAsync(
        IKubernetes client,
        WebServiceInKubernetes service) => WebServiceKubernetesResourceManager.DeleteAsync(
        client,
        new WebServiceKubernetesCleanup(service.WebService.Name, Namespace, service.PlacementIdentity));

    private static IKubernetesObject<V1ObjectMeta>? Read(
        FakeKubernetesApi api,
        WebServiceInKubernetes service,
        string kind) => kind switch
    {
        "HorizontalPodAutoscaler" => api.Get<V2HorizontalPodAutoscaler>(Namespace, service.AutoscalerName),
        "Ingress" => api.Get<V1Ingress>(Namespace, service.IngressName),
        "Service" => api.Get<V1Service>(Namespace, service.ServiceName),
        "Deployment" => api.Get<V1Deployment>(Namespace, service.DeploymentName),
        "ConfigMap" => api.Get<V1ConfigMap>(Namespace, service.ConfigMapName),
        "Secret" => api.Get<V1Secret>(Namespace, service.TlsSecretName),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static IKubernetesObject<V1ObjectMeta> Disown(
        FakeKubernetesApi api,
        WebServiceInKubernetes service,
        string kind)
    {
        return kind switch
        {
            "HorizontalPodAutoscaler" => Modify<V2HorizontalPodAutoscaler>(service.AutoscalerName),
            "Ingress" => Modify<V1Ingress>(service.IngressName),
            "Service" => Modify<V1Service>(service.ServiceName),
            "Deployment" => Modify<V1Deployment>(service.DeploymentName),
            "ConfigMap" => Modify<V1ConfigMap>(service.ConfigMapName),
            "Secret" => api.Modify<V1Secret>(
                Namespace,
                service.TlsSecretName,
                item => item.Metadata.Annotations["cert-manager.io/certificate-name"] = "foreign")!,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        T Modify<T>(string name)
            where T : class, IKubernetesObject<V1ObjectMeta> => api.Modify<T>(
            Namespace,
            name,
            item => item.Metadata.Labels["vpole.cloud/resource-id"] = "foreign")!;
    }

    private static void AssertUnchanged(
        IKubernetesObject<V1ObjectMeta> foreign,
        IKubernetesObject<V1ObjectMeta>? current)
    {
        Assert.Equal(foreign.Metadata.Uid, current?.Metadata.Uid);
        Assert.Equal(foreign.Metadata.ResourceVersion, current?.Metadata.ResourceVersion);
    }

    private static FakeKubernetesApi CreateApi() => new FakeKubernetesApi().AddNamespace(Namespace);

    private static WebServiceResourceDeploymentMetadata Metadata(string releaseId) =>
        WebServiceResourceDeploymentMetadata.Create(releaseId, 1, 1, DateTime.UnixEpoch);

    private static WebServiceInKubernetes Subject(string targetId = "target")
    {
        var service = WebServiceFactory.Create(
            "api",
            WebServiceTestData.TenantId,
            "507f1f77bcf86cd799439032",
            "507f1f77bcf86cd799439033",
            WebServiceTestData.CreateSpec(),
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
