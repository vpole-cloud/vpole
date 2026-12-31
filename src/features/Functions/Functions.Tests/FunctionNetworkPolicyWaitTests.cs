// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using k8s;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Functions.Protocol;
using Pole.Testing.Kubernetes;
using Xunit;
using Xunit.Sdk;

namespace Pole.Features.Functions.Tests;

/// <summary>The Deployment of a revision is written once, but follows the setting of the cluster.</summary>
public sealed class FunctionNetworkPolicyWaitTests
{
    private const string Namespace = "pole-functions";
    private const string Image = "registry.example.test/busybox";
    private static readonly FunctionApp App = CreateApp();
    private static readonly FunctionRevision Active = Revision(1, new ActiveFunctionRevisionStatus(default));
    private static readonly FunctionRevision Pending = Revision(2, new ProvisioningFunctionRevisionStatus());

    [Theory]
    [InlineData(NetworkPolicyReadiness.EnforcementAttested, false, true)]
    [InlineData(NetworkPolicyReadiness.EnforcementAttested, true, false)]
    [InlineData(NetworkPolicyReadiness.IsolationNotEnforced, false, false)]
    public async Task New_revision_waits_unless_the_cluster_needs_no_wait(
        NetworkPolicyReadiness readiness,
        bool enforcedFromPodStart,
        bool waits)
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);

        Assert.IsType<FunctionRevisionKubernetesMutationCompleted>(
            (await Manager(api, readiness, enforcedFromPodStart).ApplyAsync(InKubernetes(Active))).Value);

        Assert.Equal(waits ? [Image] : [], WaitImages(api, Active));
    }

    [Fact]
    public async Task Deployment_follows_the_setting_for_the_active_and_the_pending_revision()
    {
        var api = CreateApi(Active, Pending);

        await ApplyAsync(api, enforcedFromPodStart: false);
        Assert.Equal([Image], WaitImages(api, Active));
        Assert.Equal([Image], WaitImages(api, Pending));

        await ApplyAsync(api, enforcedFromPodStart: true);
        Assert.Empty(WaitImages(api, Active));
        Assert.Empty(WaitImages(api, Pending));
    }

    /// <summary>
    ///     Everything else belongs to the revision. The stored Deployment differs here from what vPole would write today,
    ///     as after a changed compute profile, a renewed key or a new address of the collector.
    /// </summary>
    [Fact]
    public async Task Only_the_wait_changes_in_a_stored_Deployment()
    {
        var api = CreateApi(Active);
        api.Modify<V1Deployment>(
            Namespace,
            Name(Active),
            item =>
            {
                item.Spec.Replicas = 3;
                item.Metadata.Annotations[FunctionRevisionInKubernetes.ScaleGenerationAnnotation] = "7";
                item.Spec.Template.Spec.NodeSelector = new Dictionary<string, string> { ["pool"] = "former" };
                item.Spec.Template.Spec.Containers[0].Resources.Limits["memory"] = new ResourceQuantity("1Gi");
                item.Spec.Template.Spec.Containers[0].Env.Add(new V1EnvVar { Name = "FORMER", Value = "kept" });
            });
        var before = WithoutTheWait(api);

        await ApplyAsync(api, enforcedFromPodStart: false);

        Assert.Equal([Image], WaitImages(api, Active));
        Assert.Equal(before, WithoutTheWait(api));
    }

    [Fact]
    public async Task Unchanged_setting_writes_nothing_and_so_restarts_no_pod()
    {
        var api = CreateApi(Active);
        await ApplyAsync(api, enforcedFromPodStart: false);
        // Kubernetes fills in what vPole leaves out.
        api.Modify<V1Deployment>(
            Namespace,
            Name(Active),
            item => item.Spec.Template.Spec.InitContainers[0].TerminationMessagePath = "/dev/termination-log");
        var version = api.Get<V1Deployment>(Namespace, Name(Active))!.Metadata.ResourceVersion;

        await ApplyAsync(api, enforcedFromPodStart: false);

        Assert.Equal(version, api.Get<V1Deployment>(Namespace, Name(Active))!.Metadata.ResourceVersion);
    }

    [Fact]
    public async Task Scale_decision_between_the_read_and_the_write_is_kept()
    {
        var api = CreateApi(Active);
        var gate = api.Gate(request => request.Is("update", "deployments", Name(Active)));

        var update = Manager(api).UpdateNetworkPolicyWaitAsync(InKubernetes(Active));
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        api.Modify<V1Deployment>(Namespace, Name(Active), item => item.Spec.Replicas = 4);
        gate.Release();

        Assert.IsType<FunctionRevisionKubernetesMutationCompleted>((await update).Value);
        Assert.Equal(4, api.Get<V1Deployment>(Namespace, Name(Active))!.Spec.Replicas);
        Assert.Equal([Image], WaitImages(api, Active));
    }

    [Fact]
    public async Task Revision_without_a_Deployment_gets_none_here()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);

        Assert.IsType<FunctionRevisionKubernetesMutationCompleted>(
            (await Manager(api).UpdateNetworkPolicyWaitAsync(InKubernetes(Pending))).Value);

        Assert.Empty(api.List<V1Deployment>(Namespace));
    }

    /// <summary>A failed deployment would stop the traffic of the function until the next attempt.</summary>
    [Fact]
    public async Task Failed_update_does_not_fail_the_deployment_and_is_repeated_by_the_next_apply()
    {
        var api = CreateApi(Active);
        api.Fail(
            request => request.Is("update", "deployments", Name(Active)),
            HttpStatusCode.InternalServerError,
            times: 1);

        await ApplyAsync(api, enforcedFromPodStart: false);
        Assert.Empty(WaitImages(api, Active));

        await ApplyAsync(api, enforcedFromPodStart: false);
        Assert.Equal([Image], WaitImages(api, Active));
    }

    [Fact]
    public async Task Only_a_held_pod_of_this_revision_is_waiting()
    {
        var api = CreateApi(Active, Pending);
        Assert.Null(await Manager(api).ReadStartProblemAsync(InKubernetes(Active)));

        api.Seed(HeldPod(Pending));
        Assert.Null(await Manager(api).ReadStartProblemAsync(InKubernetes(Active)));
        Assert.Equal(
            KubernetesWorkloadObservation.WaitingForNetworkPolicy,
            await Manager(api).ReadStartProblemAsync(InKubernetes(Pending)));
    }

    /// <summary>A cluster that does not answer is no fault of the function, and it never replaces the failure.</summary>
    [Fact]
    public async Task Without_an_answer_there_is_no_reason()
    {
        var api = CreateApi(Active, Pending);
        api.Seed(HeldPod(Pending));

        using var expired = new CancellationTokenSource();
        await expired.CancelAsync();
        Assert.Null(await Manager(api).ReadStartProblemAsync(InKubernetes(Pending), expired.Token));
        Assert.Null(
            await Manager(api, clients: new BrokenClientProvider()).ReadStartProblemAsync(InKubernetes(Pending)));
        api.Fail(request => request.Is("list", "pods"), HttpStatusCode.Forbidden);
        Assert.Null(await Manager(api).ReadStartProblemAsync(InKubernetes(Pending)));
    }

    private static V1Pod HeldPod(FunctionRevision revision) => new()
    {
        ApiVersion = "v1",
        Kind = "Pod",
        Metadata = new V1ObjectMeta
        {
            Name = $"{Name(revision)}-pod",
            NamespaceProperty = Namespace,
            Labels = InKubernetes(revision).ToDeployment().Spec.Template.Metadata.Labels,
        },
        Status = new V1PodStatus
        {
            Phase = "Pending",
            InitContainerStatuses =
            [
                new V1ContainerStatus
                {
                    Name = NetworkPolicyWait.WorkloadContainer,
                    State = new V1ContainerState { Running = new V1ContainerStateRunning() },
                },
            ],
        },
    };

    private static async Task ApplyAsync(FakeKubernetesApi api, bool enforcedFromPodStart)
    {
        IResourceDeploymentAdapter adapter = new FunctionResourceDeploymentAdapter(
            (
                _, _,
                _) => Task.FromResult<FunctionApp?>(App),
            (_, _) => throw new XunitException("Only deletion loads every revision in the adapter."),
            (_, _) => Task.FromResult(new FunctionAppRevisionReferences(Active, Pending, Pending)),
            Manager(api, enforcedFromPodStart: enforcedFromPodStart),
            new FunctionFinishedRevisionCleanup(
                (_, _) => Task.FromResult<IReadOnlyList<FunctionRevision>>([Active, Pending]),
                new FixedKubernetesClientProvider(api.CreateClient()),
                NullLogger<FunctionFinishedRevisionCleanup>.Instance),
            (_, _) => Task.FromResult<ReconcileResourceIngressPolicyOutcome>(new ResourceIngressPolicyApplied()),
            (_, _) => throw new XunitException("Only egress needs the telemetry destinations."),
            NullLogger<FunctionResourceDeploymentAdapter>.Instance);

        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await adapter.ApplyAsync(Context()));
    }

    private static FunctionRevisionKubernetesManager Manager(
        FakeKubernetesApi api,
        NetworkPolicyReadiness readiness = NetworkPolicyReadiness.EnforcementAttested,
        bool enforcedFromPodStart = false,
        IKubernetesClientProvider? clients = null) => new(
        clients ?? new FixedKubernetesClientProvider(api.CreateClient()),
        (id, _) => Task.FromResult(new LookupDeploymentTargetOutcome(Target(id, readiness, enforcedFromPodStart))),
        (_, _) => Task.FromResult<EnsureRuntimeCellIngressBaselineOutcome>(new RuntimeCellIngressBaselineReady()),
        [],
        new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new NetworkPolicyWaitOptions { Image = Image }));

    private static DeploymentTargetLookupDto Target(
        string id,
        NetworkPolicyReadiness readiness,
        bool enforcedFromPodStart) => new(
        id,
        "Target",
        "cluster",
        "InCluster",
        ConnectionVersion: 1,
        new DeploymentTargetWorkloadConfigurationLookupDto(
            Revision: 1,
            Ingress: null,
            new DeploymentTargetNetworkSourcesDto(
                ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty.Add(
                    "functions/gateway",
                    new DeploymentTargetCidrNetworkSourceDto("192.0.2.9/32"))),
            DeploymentTargetNetworkDestinationsDto.None),
        Revision: 1,
        Enabled: true,
        AcceptsWorkloads: true,
        DeletionRequested: false,
        HealthStatus: "Healthy",
        TechnicalName: "target",
        NetworkPolicy: new DeploymentTargetNetworkPolicyDto(
            NetworkPolicyEnforcementStatus.Supported,
            readiness,
            NetworkPolicyReason.OperatorAttestedSupported,
            DateTime.UnixEpoch,
            NetworkPolicyEvidenceSource.OperatorAttestation,
            OverrideEnabled: false,
            enforcedFromPodStart));

    private static IEnumerable<string> WaitImages(FakeKubernetesApi api, FunctionRevision revision) =>
        (api.Get<V1Deployment>(Namespace, Name(revision))!.Spec.Template.Spec.InitContainers ?? []).Select(container =>
            container.Image);

    private static string WithoutTheWait(FakeKubernetesApi api)
    {
        var deployment = api.Get<V1Deployment>(Namespace, Name(Active))!;
        deployment.Spec.Template.Spec.InitContainers = null;
        deployment.Metadata.ResourceVersion = null;
        deployment.Metadata.Generation = null;
        return KubernetesJson.Serialize(deployment);
    }

    private static FakeKubernetesApi CreateApi(params FunctionRevision[] revisions)
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        foreach (var revision in revisions)
            api.Seed(InKubernetes(revision).ToDeployment());
        return api;
    }

    private static string Name(FunctionRevision revision) => InKubernetes(revision).ResourceName;

    private static FunctionRevisionInKubernetes InKubernetes(FunctionRevision revision) => new(
        App,
        revision,
        new FunctionResourcePlacement(
            App.Placement.ResourceDeploymentId,
            App.Placement.RuntimeCellId,
            App.Placement.DeploymentTargetId,
            Namespace,
            "507f1f77bcf86cd799439044",
            DeploymentPlacements.Compute));

    private static FunctionRevision Revision(int number, FunctionRevisionStatus status) =>
        FunctionRevision.CreateProvisioning(
                $"507f1f77bcf86cd79943900{number}",
                App.TenantId,
                App.Id,
                number,
                Spec().ToRevisionSpec(),
                DateTimeOffset.UnixEpoch) with
            {
                Status = status,
            };

    private static FunctionApp CreateApp() => FunctionAppFactory.Create(
                "tenant-1",
                "507f1f77bcf86cd799439013",
                new FunctionPlacementIdentity(
                    "507f1f77bcf86cd799439091",
                    "507f1f77bcf86cd799439092",
                    "507f1f77bcf86cd799439093"),
                "orders",
                "orders",
                Spec(),
                [],
                DateTimeOffset.UnixEpoch)
            .FunctionApp with
        {
            Id = "507f1f77bcf86cd799439012",
            ActiveRevisionId = "507f1f77bcf86cd799439001",
            PendingRevisionId = "507f1f77bcf86cd799439002",
        };

    private static FunctionRevisionSpecInput Spec() => new(
        new FunctionImage("registry.example", "team/functions", "v1", Digest: null, PullSecretName: null),
        PoleFunctionProtocol.Version,
        new FunctionConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretReference>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 4, 2, 8, 30, 30),
        [],
        InternetAccess: false);

    private static ResourceDeploymentReconciliationContext Context() => new(
        new ResourceDeploymentReconciliationSnapshot(
            App.Placement.ResourceDeploymentId,
            App.TenantId,
            FunctionResourceDeployment.ResourceType,
            App.Id,
            App.ResourceGroupId,
            "507f1f77bcf86cd799439044",
            App.Placement.RuntimeCellId,
            ResourceRevision: 1,
            FixedReplicas: 1,
            DesiredGeneration: 2,
            UpdatedAtUtc: DateTime.UnixEpoch,
            new ResourceDeploymentResolvedPlacementSnapshot(
                App.Placement.DeploymentTargetId,
                TargetWorkloadConfigurationRevision: 1,
                Namespace,
                Ingress: null,
                Storage: null,
                Compute: null!)));

    /// <summary>The settings of the cluster cannot be read, which is no error of Kubernetes.</summary>
    private sealed class BrokenClientProvider : IKubernetesClientProvider
    {
        public Task<IKubernetes> GetAsync(string deploymentTargetId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The stored settings cannot be read.");

        public Task<IKubernetes> GetForCleanupAsync(
            string deploymentTargetId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IKubernetes> GetDefaultAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
