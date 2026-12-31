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
public sealed class WebServicePodRestartTests
{
    private const string Namespace = "workloads";

    [Fact]
    public Task Verification_of_the_same_release_keeps_the_pods() =>
        AssertPodsAsync(Subject(), Metadata("release-1"), kept: true);

    [Fact]
    public Task Hostname_change_keeps_the_pods() => AssertPodsAsync(
        Subject(hosts: ["api.example.test", "custom.example.test"]),
        Metadata("release-2", generation: 2, revision: 2),
        kept: true);

    [Fact]
    public Task Verification_after_a_release_that_only_moved_the_revision_keeps_the_pods() => AssertPodsAsync(
        Subject(),
        Metadata("release-2", generation: 1, revision: 2),
        kept: true);

    [Fact]
    public Task Removed_probes_replace_the_pods()
    {
        var subject = Subject();
        var spec = subject.WebService.Spec;
        return AssertPodsAsync(
            subject with
            {
                WebService = subject.WebService with { Spec = spec with { Probes = new ProbeSpec(null, null, null) } },
            },
            Metadata("release-2", generation: 2, revision: 2),
            kept: false);
    }

    [Fact]
    public Task New_configuration_hash_replaces_the_pods() => AssertPodsAsync(
        Subject() with { ConfigurationHash = "new" },
        Metadata("release-1"),
        kept: false);

    [Fact]
    public Task Redeploy_replaces_the_pods()
    {
        var subject = Subject();
        return AssertPodsAsync(
            subject with { WebService = subject.WebService.Redeploy() },
            Metadata("release-2", generation: 2, revision: 2),
            kept: false);
    }

    [Fact]
    public Task Image_update_with_the_same_tag_replaces_the_pods()
    {
        var subject = Subject();
        var tag = subject.WebService.Spec.Image.ResolvedImage!.Tag;
        return AssertPodsAsync(
            subject with { WebService = subject.WebService.UpdateImageTag(tag) },
            Metadata("release-2", generation: 2, revision: 2),
            kept: false);
    }

    [Fact]
    public Task Release_after_a_redeploy_keeps_its_pods()
    {
        var subject = Subject();
        var redeployed = subject with { WebService = subject.WebService.Redeploy() };
        return AssertPodsAsync(
            redeployed with { WebService = redeployed.WebService.AdvancePlacementDesiredState() },
            Metadata("release-3", generation: 3, revision: 3),
            kept: true,
            first: redeployed);
    }

    private static async Task AssertPodsAsync(
        WebServiceInKubernetes next,
        WebServiceResourceDeploymentMetadata metadata,
        bool kept,
        WebServiceInKubernetes? first = null)
    {
        var api = CreateApi();
        using var client = api.CreateClient();
        Assert.IsType<WebServiceKubernetesApplied>(
            (await WebServiceKubernetesResourceManager.ApplyAsync(client, first ?? Subject(), Metadata("release-1")))
            .Value);
        var before = await PodUidsAsync(client);
        Assert.Equal(2, before.Length);

        Assert.IsType<WebServiceKubernetesApplied>(
            (await WebServiceKubernetesResourceManager.ApplyAsync(client, next, metadata)).Value);

        var after = await PodUidsAsync(client);
        Assert.Equal(2, after.Length);
        Assert.Equal(kept ? before : [], after.Intersect(before));
        var observed = Assert.IsType<ObservedWorkload>(
            await KubernetesWorkloadObservation.DeploymentAsync(
                client,
                next.DeploymentName,
                Namespace,
                next.PlacementIdentity,
                metadata.DesiredGeneration,
                CancellationToken.None));
        Assert.True(observed.Ready);
        Assert.All(observed.Pods, pod => Assert.Equal(metadata.ReleaseId, pod.ReleaseId));
    }

    private static async Task<string[]> PodUidsAsync(IKubernetes client) =>
        (await client.CoreV1.ListNamespacedPodAsync(Namespace)).Items.Select(pod => pod.Metadata.Uid).Order().ToArray();

    private static FakeKubernetesApi CreateApi() => new FakeKubernetesApi()
        .AddNamespace(Namespace)
        .SimulateControllers();

    private static WebServiceResourceDeploymentMetadata Metadata(
        string releaseId,
        long generation = 1,
        long revision = 1) => WebServiceResourceDeploymentMetadata.Create(
        releaseId,
        generation,
        revision,
        DateTime.UnixEpoch.AddDays(revision));

    private static WebServiceInKubernetes Subject(string targetId = "target", string[]? hosts = null)
    {
        var service = WebServiceFactory.Create(
            "api",
            WebServiceTestData.TenantId,
            "507f1f77bcf86cd799439032",
            "507f1f77bcf86cd799439033",
            WebServiceTestData.CreateSpec(),
            WebServiceExposure.Create(WebServiceExposureMode.Public),
            WebServiceFactory.DefaultOptions with { Id = "507f1f77bcf86cd799439031" });
        return service.ToKubernetes(
            Namespace,
            new ResourceDeploymentIngressConfiguration(
                "nginx-private",
                "pole-private-issuer",
                "example.test",
                [.. hosts ?? ["api.example.test"]]),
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
