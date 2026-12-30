// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using k8s;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Kubernetes;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Kubernetes;
using Pole.Features.WebServices.Domain;
using Pole.Functions.Protocol;
using Pole.Testing.Kubernetes;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

/// <summary>Resources of different kinds share a namespace, so a name that a user chose must not make them meet.</summary>
public sealed class WorkloadNameCollisionTests
{
    private const string Namespace = "workloads";
    private const string Tenant = "507f1f77bcf86cd799439011";
    private const string Group = "507f1f77bcf86cd799439013";

    private static readonly ResourceDeploymentComputeConfiguration Compute = new(
        "507f1f77bcf86cd799439019",
        "target",
        "General purpose",
        new ResourceDeploymentComputeResourceValues(250, 128),
        new ResourceDeploymentComputeResourceValues(1000, 256),
        ComputeArchitecture.Any,
        [],
        [],
        [],
        [],
        [],
        RuntimeClassName: null);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Redis_and_web_service_with_one_name_keep_their_own_objects(bool redisFirst)
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        var redis = Redis("cache");
        var web = Web("cache");

        if (redisFirst)
            await ApplyAsync(client, redis);
        await ApplyAsync(client, web);
        if (!redisFirst)
            await ApplyAsync(client, redis);

        AssertOwned(api, redis);
        AssertOwned(api, web);
        Assert.Equal(6379, Assert.Single(api.Get<V1Service>(Namespace, redis.ServiceName)!.Spec.Ports).Port);
        Assert.Equal(80, Assert.Single(api.Get<V1Service>(Namespace, web.ServiceName)!.Spec.Ports).Port);
    }

    [Fact]
    public async Task Deleting_a_redis_keeps_the_objects_of_a_web_service_with_the_same_name()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        var redis = Redis("cache");
        var web = Web("cache");
        await ApplyAsync(client, redis);
        await ApplyAsync(client, web);

        await DeleteAsync(client, redis);

        AssertOwned(api, web);
        Assert.Null(api.Get<V1StatefulSet>(Namespace, redis.StatefulSetName));
    }

    [Fact]
    public async Task Deleting_a_web_service_keeps_the_objects_of_a_redis_with_the_same_name()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        var redis = Redis("cache");
        var web = Web("cache");
        await ApplyAsync(client, web);
        await ApplyAsync(client, redis);

        await DeleteAsync(client, web);

        AssertOwned(api, redis);
        Assert.Null(api.Get<V1Deployment>(Namespace, web.DeploymentName));
    }

    [Fact]
    public async Task Function_revision_does_not_take_over_a_web_service_that_has_its_name()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        var function = Function();
        var web = Web(function.ResourceName);
        await ApplyAsync(client, web);

        await ApplyAsync(client, function);

        AssertOwned(api, web);
        AssertOwned(api, function);
    }

    [Fact]
    public async Task Deleting_a_web_service_keeps_a_function_revision_that_has_its_name()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        var function = Function();
        await ApplyAsync(client, function);

        await DeleteAsync(client, Web(function.ResourceName));

        AssertOwned(api, function);
    }

    private static void AssertOwned(FakeKubernetesApi api, RedisInKubernetes redis)
    {
        AssertOwner(api.Get<V1StatefulSet>(Namespace, redis.StatefulSetName), redis.PlacementIdentity);
        AssertOwner(api.Get<V1Service>(Namespace, redis.ServiceName), redis.PlacementIdentity);
    }

    private static void AssertOwned(FakeKubernetesApi api, WebServiceInKubernetes web)
    {
        AssertOwner(api.Get<V1ConfigMap>(Namespace, web.ConfigMapName), web.PlacementIdentity);
        AssertOwner(api.Get<V1Deployment>(Namespace, web.DeploymentName), web.PlacementIdentity);
        AssertOwner(api.Get<V1Service>(Namespace, web.ServiceName), web.PlacementIdentity);
    }

    private static void AssertOwned(FakeKubernetesApi api, FunctionRevisionInKubernetes function) => Assert.Equal(
        function.App.Id,
        api.Get<V1Deployment>(Namespace, function.DeploymentName)?.Metadata.Labels[PoleMetadataKeys.ResourceId]);

    private static void AssertOwner(IKubernetesObject<V1ObjectMeta>? item, WorkloadIdentityLabels identity)
    {
        Assert.NotNull(item);
        Assert.Equal(identity.ToDictionary(), item.Metadata.Labels);
    }

    private static async Task ApplyAsync(IKubernetes client, RedisInKubernetes redis) =>
        Assert.IsType<RedisKubernetesApplied>(
            (await RedisKubernetesResourceManager.ApplyAsync(
                client,
                redis,
                RedisResourceDeploymentMetadata.Create(1, DateTime.UnixEpoch))).Value);

    private static async Task ApplyAsync(IKubernetes client, WebServiceInKubernetes web) =>
        Assert.IsType<WebServiceKubernetesApplied>(
            (await WebServiceKubernetesResourceManager.ApplyAsync(
                client,
                web,
                WebServiceResourceDeploymentMetadata.Create("release-1", 1, 1, DateTime.UnixEpoch))).Value);

    private static async Task ApplyAsync(IKubernetes client, FunctionRevisionInKubernetes function) =>
        Assert.IsType<FunctionRevisionKubernetesMutationCompleted>(
            (await FunctionManager(client).ApplyAsync(function)).Value);

    private static async Task DeleteAsync(IKubernetes client, RedisInKubernetes redis) =>
        Assert.IsType<RedisKubernetesDeleted>(
            (await RedisKubernetesResourceManager.DeleteAsync(
                client,
                new RedisKubernetesCleanup(redis.Redis.Name, Namespace, redis.PlacementIdentity))).Value);

    private static async Task DeleteAsync(IKubernetes client, WebServiceInKubernetes web) =>
        Assert.IsType<WebServiceKubernetesDeleted>(
            (await WebServiceKubernetesResourceManager.DeleteAsync(
                client,
                new WebServiceKubernetesCleanup(web.WebService.Name, Namespace, web.PlacementIdentity))).Value);

    private static RedisInKubernetes Redis(string name)
    {
        var redis = RedisFactory.Create(
            tenantId: Tenant,
            name: name,
            resourceGroupId: Group,
            spec: new RedisSpec(new Storage(1, "507f1f77bcf86cd799439018")),
            options: RedisFactory.DefaultCreateOptions with { Id = "507f1f77bcf86cd799439012" });
        return redis.ToKubernetes(
            Namespace,
            new ResourceDeploymentStorageConfiguration("507f1f77bcf86cd799439018", "standard"),
            Compute,
            Identity(RedisResourceDeployment.KubernetesResourceTypeLabel, redis.Id));
    }

    private static WebServiceInKubernetes Web(string name)
    {
        var service = WebServiceFactory.Create(
            name,
            Tenant,
            Group,
            "507f1f77bcf86cd799439014",
            TestData.ValidWebServiceSpec().ToDomain(),
            WebServiceExposure.Create(),
            WebServiceFactory.DefaultOptions with { Id = "507f1f77bcf86cd799439022" });
        return service.ToKubernetes(
            Namespace,
            null,
            Compute,
            1,
            Identity(WebServiceResourceDeployment.KubernetesResourceTypeLabel, service.Id));
    }

    private static WorkloadIdentityLabels Identity(string type, string id) => new(
        Tenant,
        Group,
        "scope",
        "cell",
        "target",
        type,
        id,
        "deployment-" + id);

    private static FunctionRevisionInKubernetes Function()
    {
        var created = FunctionAppFactory.Create(
            Tenant,
            Group,
            new FunctionPlacementIdentity(
                "507f1f77bcf86cd799439091",
                "507f1f77bcf86cd799439092",
                "507f1f77bcf86cd799439093"),
            "orders",
            "orders",
            new FunctionRevisionSpecInput(
                new FunctionImage("registry.example", "team/functions", "v1", null, null),
                PoleFunctionProtocol.Version,
                new FunctionConfiguration(
                    ImmutableDictionary<string, string>.Empty,
                    ImmutableDictionary<string, FunctionSecretReference>.Empty),
                new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
                new FunctionScalingPolicy(0, 5, 4, 8, 5, 30),
                [
                    new FunctionHandlerSpec(
                        "webhook",
                        4,
                        new HttpFunctionTriggerSpec("", "orders", ["POST"], FunctionExposure.Public)),
                ],
                InternetAccess: false),
            [],
            DateTimeOffset.UnixEpoch);
        return new FunctionRevisionInKubernetes(
            created.FunctionApp,
            created.Revision,
            new FunctionResourcePlacement(
                created.FunctionApp.Placement.ResourceDeploymentId,
                created.FunctionApp.Placement.RuntimeCellId,
                created.FunctionApp.Placement.DeploymentTargetId,
                Namespace,
                "507f1f77bcf86cd799439044",
                ResourceDeploymentTestData.ContractCompute(created.FunctionApp.Placement.DeploymentTargetId)));
    }

    private static FunctionRevisionKubernetesManager FunctionManager(IKubernetes client) => new(
        new FixedKubernetesClientProvider(client),
        (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(FunctionTarget(id)),
        (_, _) => Task.FromResult<EnsureRuntimeCellIngressBaselineOutcome>(new RuntimeCellIngressBaselineReady()),
        [],
        new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new NetworkPolicyWaitOptions()));

    private static DeploymentTargetLookupDto FunctionTarget(string id) => new(
        id,
        "Target",
        "cluster",
        "InCluster",
        1,
        new DeploymentTargetWorkloadConfigurationLookupDto(
            1,
            null,
            new DeploymentTargetNetworkSourcesDto(
                ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty.Add(
                    "functions/gateway",
                    new DeploymentTargetCidrNetworkSourceDto("192.0.2.9/32"))),
            DeploymentTargetNetworkDestinationsDto.None),
        1,
        true,
        true,
        false,
        "Healthy",
        TechnicalName: "test-target",
        NetworkPolicy: new DeploymentTargetNetworkPolicyDto(
            NetworkPolicyEnforcementStatus.Unknown,
            NetworkPolicyReadiness.EnforcementAttested,
            NetworkPolicyReason.EnforcementNotEstablished,
            DateTime.UnixEpoch,
            NetworkPolicyEvidenceSource.OperatorAttestation,
            OverrideEnabled: false,
            EnforcedFromPodStart: false));
}
