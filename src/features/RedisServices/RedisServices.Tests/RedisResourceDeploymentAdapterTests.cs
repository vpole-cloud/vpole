// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Options;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Kubernetes;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Testing.Kubernetes;
using Xunit;
using Redis = Pole.Features.RedisServices.Domain.Redis;

namespace Pole.Features.RedisServices.Tests;

public sealed class RedisResourceDeploymentAdapterTests
{
    public enum NativeWrite { Create, Replace, Apply }

    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string ResourceId = "507f1f77bcf86cd799439012";
    private const string ResourceGroupId = "507f1f77bcf86cd799439013";
    private const string IsolationScopeId = "507f1f77bcf86cd799439014";
    private const string RuntimeCellId = "507f1f77bcf86cd799439015";
    private const string TargetId = "507f1f77bcf86cd799439016";
    private const string DeploymentId = "507f1f77bcf86cd799439017";
    private const string StorageProfileId = "507f1f77bcf86cd799439018";
    private const string KubernetesNamespace = "exact-target-namespace";
    private const string StorageClassName = "target-fast-storage";

    private static readonly DateTime NowUtc = new(2026, 7, 29, 14, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(NativeWrite.Create)]
    [InlineData(NativeWrite.Replace)]
    [InlineData(NativeWrite.Apply)]
    public async Task PreparedResourceCannotReachNativeKubernetesWrite(NativeWrite operation)
    {
        var prepared = CreateRedis() with { Lifecycle = new PreparedRedisLifecycle() };
        var placement = CreateContext().Deployment.Placement;
        var subject = prepared.ToKubernetes(
            KubernetesNamespace,
            placement.Storage!,
            placement.Compute,
            new WorkloadIdentityLabels(
                TenantId,
                ResourceGroupId,
                IsolationScopeId,
                RuntimeCellId,
                TargetId,
                RedisResourceDeployment.KubernetesResourceTypeLabel,
                ResourceId,
                DeploymentId));
        var metadata = RedisResourceDeploymentMetadata.Create(1, NowUtc);
        using var handler = new RecordingKubernetesHandler();
        using var kubernetes = CreateKubernetes(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() => operation switch
        {
            NativeWrite.Create => RedisKubernetesResourceManager.CreateAsync(kubernetes, subject),
            NativeWrite.Replace => RedisKubernetesResourceManager.ReplaceAsync(kubernetes, subject),
            NativeWrite.Apply => RedisKubernetesResourceManager.ApplyAsync(kubernetes, subject, metadata),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        });
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task PreparedResourceCannotApplyKubernetesObjects()
    {
        var loader = new RecordingRedisLoader(CreateRedis() with { Lifecycle = new PreparedRedisLifecycle() });
        using var handler = new RecordingKubernetesHandler();
        using var kubernetes = CreateKubernetes(handler);
        var subject = new RedisResourceDeploymentAdapter(
            loader.InvokeAsync,
            new FixedKubernetesClientProvider(kubernetes),
            LookupTarget,
            Options.Create(new NetworkPolicyWaitOptions()));

        var result = await subject.ApplyAsync(CreateContext());

        var failure = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("RedisNotActive", failure.FailureCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Apply_UsesContextClientNamespaceAndResolvedStorage()
    {
        var loader = new RecordingRedisLoader(CreateRedis());
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var subject = new RedisResourceDeploymentAdapter(
            loader.InvokeAsync,
            new FixedKubernetesClientProvider(kubernetes),
            LookupTarget,
            Options.Create(new NetworkPolicyWaitOptions()));

        var result = await subject.ApplyAsync(CreateContext());

        var succeeded = Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(result);
        var endpoint = Assert.Single(succeeded.Endpoints);
        Assert.Equal("Redis", endpoint.Kind);
        Assert.Equal($"redis-cache-svc.{KubernetesNamespace}.svc.cluster.local", endpoint.Host);
        Assert.Equal(6379, endpoint.Port);
        Assert.Equal("redis", endpoint.Scheme);
        // Before the write and after it.
        Assert.Equal([(TenantId, ResourceId), (TenantId, ResourceId)], loader.Requests);
        Assert.NotNull(api.Get<V1Service>(KubernetesNamespace, "redis-cache-svc"));

        var statefulSet = api.Get<V1StatefulSet>(KubernetesNamespace, "redis-cache")!;
        Assert.Equal(StorageClassName, Assert.Single(statefulSet.Spec.VolumeClaimTemplates).Spec.StorageClassName);
        var labels = statefulSet.Metadata.Labels;
        Assert.Equal(DeploymentId, labels["vpole.cloud/resource-deployment-id"]);
        Assert.Equal(RuntimeCellId, labels["vpole.cloud/runtime-cell-id"]);
        Assert.Equal(TargetId, labels["vpole.cloud/deployment-target-id"]);
        Assert.Equal("1", statefulSet.Metadata.Annotations["vpole.cloud/deployment-generation"]);
        var resources = statefulSet.Spec.Template.Spec.Containers[0].Resources;
        Assert.Equal("250m", resources.Requests["cpu"].ToString());
        Assert.Equal("1Gi", resources.Limits["memory"].ToString());
    }

    [Theory]
    [InlineData(NetworkPolicyReadiness.EnforcementAttested, false, true)]
    [InlineData(NetworkPolicyReadiness.EnforcementAttested, true, false)]
    [InlineData(NetworkPolicyReadiness.IsolationNotEnforced, false, false)]
    public async Task Pod_waits_for_its_network_policy_when_the_cluster_needs_it(
        NetworkPolicyReadiness readiness,
        bool enforcedFromPodStart,
        bool waits)
    {
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var subject = new RedisResourceDeploymentAdapter(
            new RecordingRedisLoader(CreateRedis()).InvokeAsync,
            new FixedKubernetesClientProvider(kubernetes),
            (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(Target(id, readiness, enforcedFromPodStart)),
            Options.Create(new NetworkPolicyWaitOptions { Image = "registry.example.test/busybox" }));

        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await subject.ApplyAsync(CreateContext()));

        var pod = Assert.Single(api.List<V1StatefulSet>(KubernetesNamespace)).Spec.Template.Spec;
        Assert.Equal(
            waits ? ["registry.example.test/busybox"] : [],
            (pod.InitContainers ?? []).Select(container => container.Image));
    }

    [Fact]
    public async Task Apply_changes_nothing_and_tries_again_when_the_settings_of_the_cluster_are_unknown()
    {
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var subject = new RedisResourceDeploymentAdapter(
            new RecordingRedisLoader(CreateRedis()).InvokeAsync,
            new FixedKubernetesClientProvider(kubernetes),
            (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(
                new DeploymentTargetLookupError(new DeploymentTargetNotFound(id))),
            Options.Create(new NetworkPolicyWaitOptions()));

        var failure = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(await subject.ApplyAsync(CreateContext()));

        Assert.Equal("DeploymentTargetNotFound", failure.FailureCode);
        Assert.True(failure.Retryable);
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Missing_right_to_delete_a_held_pod_names_the_right()
    {
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var enforcedFromPodStart = false;
        var subject = new RedisResourceDeploymentAdapter(
            new RecordingRedisLoader(CreateRedis()).InvokeAsync,
            new FixedKubernetesClientProvider(kubernetes),
            (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(
                Target(id, NetworkPolicyReadiness.EnforcementAttested, enforcedFromPodStart)),
            Options.Create(new NetworkPolicyWaitOptions()));
        await subject.ApplyAsync(CreateContext());
        var statefulSet = api.Get<V1StatefulSet>(KubernetesNamespace, "redis-cache")!;
        api.Seed(
            new V1Pod
            {
                Metadata = new V1ObjectMeta
                {
                    Name = "redis-cache-0",
                    NamespaceProperty = KubernetesNamespace,
                    Labels = statefulSet.Spec.Template.Metadata.Labels,
                    OwnerReferences =
                    [
                        new V1OwnerReference
                        {
                            ApiVersion = "apps/v1",
                            Kind = "StatefulSet",
                            Name = "redis-cache",
                            Uid = statefulSet.Metadata.Uid,
                        },
                    ],
                },
                Spec = statefulSet.Spec.Template.Spec,
                Status = new V1PodStatus
                {
                    InitContainerStatuses =
                    [
                        new V1ContainerStatus
                        {
                            Name = NetworkPolicyWait.WorkloadContainer,
                            Image = "image",
                            ImageID = "",
                            State = new V1ContainerState { Running = new V1ContainerStateRunning() },
                        },
                    ],
                },
            });
        api.Fail(request => request.Is("delete", "pods", "redis-cache-0"), HttpStatusCode.Forbidden);
        enforcedFromPodStart = true;

        var failure = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(await subject.ApplyAsync(CreateContext()));

        Assert.Equal("KubernetesPodDeletionForbidden", failure.FailureCode);
        Assert.Contains("allow vPole to delete pods", failure.FailureMessage, StringComparison.Ordinal);
        Assert.True(failure.Retryable);
    }

    [Fact]
    public async Task Object_of_another_owner_is_reported_and_tried_again()
    {
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var subject = new RedisResourceDeploymentAdapter(
            new RecordingRedisLoader(CreateRedis()).InvokeAsync,
            new FixedKubernetesClientProvider(kubernetes),
            LookupTarget,
            Options.Create(new NetworkPolicyWaitOptions()));
        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await subject.ApplyAsync(CreateContext()));
        api.Modify<V1Service>(
            KubernetesNamespace,
            "redis-cache-svc",
            service => service.Metadata.Labels["vpole.cloud/resource-id"] = "foreign");

        foreach (var result in new[]
                     { await subject.ApplyAsync(CreateContext()), await subject.DeleteAsync(CreateContext()) })
        {
            var failure = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
            Assert.Equal("KubernetesOwnershipConflict", failure.FailureCode);
            Assert.True(failure.Retryable);
        }
    }

    [Fact]
    public async Task Apply_WithoutResolvedStorage_FailsBeforeLookupOrKubernetes()
    {
        var loader = new RecordingRedisLoader(CreateRedis());
        using var handler = new RecordingKubernetesHandler();
        using var kubernetes = CreateKubernetes(handler);
        var subject = new RedisResourceDeploymentAdapter(
            loader.InvokeAsync,
            new FixedKubernetesClientProvider(kubernetes),
            LookupTarget,
            Options.Create(new NetworkPolicyWaitOptions()));

        var result = await subject.ApplyAsync(CreateContext(includeStorage: false));

        var failed = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal("StorageConfigurationMissing", failed.FailureCode);
        Assert.False(failed.Retryable);
        Assert.Empty(loader.Requests);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Delete_UsesContextClientAndPersistedNamespace()
    {
        var loader = new RecordingRedisLoader(CreateRedis());
        var api = CreateApi();
        using var kubernetes = api.CreateClient();
        var subject = new RedisResourceDeploymentAdapter(
            loader.InvokeAsync,
            new FixedKubernetesClientProvider(kubernetes),
            LookupTarget,
            Options.Create(new NetworkPolicyWaitOptions()));
        await subject.ApplyAsync(CreateContext());
        loader.Requests.Clear();

        var result = await subject.DeleteAsync(CreateContext());

        var succeeded = Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(result);
        Assert.Empty(succeeded.Endpoints);
        Assert.Equal([(TenantId, ResourceId)], loader.Requests);
        Assert.Empty(api.List<V1StatefulSet>());
        Assert.Empty(api.List<V1Service>());
    }

    private static Task<LookupDeploymentTargetOutcome> LookupTarget(string id, CancellationToken ct) =>
        Task.FromResult<LookupDeploymentTargetOutcome>(
            Target(id, NetworkPolicyReadiness.EnforcementAttested, enforcedFromPodStart: false));

    private static DeploymentTargetLookupDto Target(
        string id,
        NetworkPolicyReadiness readiness,
        bool enforcedFromPodStart) => new(
        id,
        "Target",
        "cluster",
        "Kubeconfig",
        ConnectionVersion: 1,
        new DeploymentTargetWorkloadConfigurationLookupDto(
            Revision: 1,
            Ingress: null,
            new DeploymentTargetNetworkSourcesDto(ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty),
            DeploymentTargetNetworkDestinationsDto.None),
        Revision: 1,
        Enabled: true,
        AcceptsWorkloads: true,
        DeletionRequested: false,
        "Healthy",
        TechnicalName: "target",
        DeploymentTargetNetworkPolicyDto.Unknown with
        {
            Readiness = readiness,
            EnforcedFromPodStart = enforcedFromPodStart,
        });

    private static FakeKubernetesApi CreateApi() => new FakeKubernetesApi().AddNamespace(KubernetesNamespace);

    private static IKubernetes CreateKubernetes(DelegatingHandler handler) => new Kubernetes(
        new KubernetesClientConfiguration
        {
            Host = "http://exact-target.test",
        },
        handler);

    private static ResourceDeploymentReconciliationContext CreateContext(bool includeStorage = true)
    {
        var placement = new ResourceDeploymentResolvedPlacementSnapshot(
            TargetId,
            TargetWorkloadConfigurationRevision: 1,
            KubernetesNamespace,
            Ingress: null,
            includeStorage ? new ResourceDeploymentStorageConfiguration(StorageProfileId, StorageClassName) : null,
            new ResourceDeploymentComputeConfiguration(
                "507f1f77bcf86cd799439019",
                TargetId,
                "General purpose",
                new ResourceDeploymentComputeResourceValues(250, 256),
                new ResourceDeploymentComputeResourceValues(1000, 1024),
                ComputeArchitecture.Any,
                [],
                [],
                [],
                [],
                [],
                RuntimeClassName: null));
        var deployment = new ResourceDeploymentReconciliationSnapshot(
            DeploymentId,
            TenantId,
            RedisResourceDeployment.ResourceType,
            ResourceId,
            ResourceGroupId,
            IsolationScopeId,
            RuntimeCellId,
            ResourceRevision: 1,
            FixedReplicas: 1,
            DesiredGeneration: 1,
            UpdatedAtUtc: NowUtc,
            Placement: placement);

        return new ResourceDeploymentReconciliationContext(deployment);
    }

    private static Redis CreateRedis() => RedisFactory.Create(
        tenantId: TenantId,
        name: "cache",
        resourceGroupId: ResourceGroupId,
        spec: new RedisSpec(new Storage(12, StorageProfileId)),
        options: RedisFactory.DefaultCreateOptions with
        {
            Id = ResourceId,
            Tags = ImmutableHashSet.Create("cache"),
        });

    private sealed class RecordingRedisLoader(
        Redis redis
    )
    {
        public List<(string TenantId, string ResourceId)> Requests { get; } = [];

        public Task<Redis?> InvokeAsync(
            string tenantId,
            string redisId,
            CancellationToken cancellationToken = default)
        {
            Requests.Add((tenantId, redisId));
            return Task.FromResult<Redis?>(redis);
        }
    }

    private sealed class RecordingKubernetesHandler : DelegatingHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!.AbsolutePath, body));
            return new HttpResponseMessage(
                request.Method == HttpMethod.Delete ? HttpStatusCode.OK : HttpStatusCode.Created)
            {
                RequestMessage = request,
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Path,
        string Body
    );
}
