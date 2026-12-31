// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Functions.Protocol;
using Pole.Testing.Kubernetes;
using Xunit;
using Xunit.Sdk;

namespace Pole.Features.Functions.Tests;

public sealed class FunctionFinishedRevisionCleanupTests
{
    private const string Namespace = "pole-functions";
    private const string AppId = "507f1f77bcf86cd799439012";
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly FunctionApp App = CreateApp();
    private static readonly FunctionRevision Retired = Revision(1, new RetiredFunctionRevisionStatus(Now));

    private static readonly FunctionRevision Failed = Revision(
        2,
        new FailedFunctionRevisionStatus(
            new FunctionRevisionFailure("image-pull", "Image could not be pulled.", Reason: null)));

    private static readonly FunctionRevision Draining = Revision(3, new DrainingFunctionRevisionStatus(Now, Now));
    private static readonly FunctionRevision Active = Revision(4, new ActiveFunctionRevisionStatus(Now));
    private static readonly FunctionRevision Pending = Revision(5, new ProvisioningFunctionRevisionStatus());

    [Fact]
    public async Task Apply_keeps_only_the_objects_of_active_pending_and_draining_revisions()
    {
        var api = CreateApi(Retired, Failed, Draining, Active, Pending);

        await ApplyAsync(api, Retired, Failed, Draining, Active, Pending);

        AssertObjects(api, Draining, Active, Pending);
    }

    /// <summary>
    ///     A permanent deployment failure fails the waiting revision without scaling it down, so an instance that it had
    ///     already started keeps running until this cleanup.
    /// </summary>
    [Fact]
    public async Task Failed_revision_that_kept_its_bootstrap_instance_is_removed()
    {
        var api = CreateApi(Failed, Active);
        api.Modify<V1Deployment>(
            Namespace,
            Name(Failed),
            item =>
            {
                item.Spec.Replicas = 1;
                item.Status = new V1DeploymentStatus { Replicas = 1, ReadyReplicas = 1, AvailableReplicas = 1 };
            });
        Assert.Equal(1, api.Get<V1Deployment>(Namespace, Name(Failed))!.Status.ReadyReplicas);

        await ApplyAsync(api, Failed, Active);

        AssertObjects(api, Active);
    }

    [Theory]
    [InlineData("vpole.cloud/tenant-id")]
    [InlineData("vpole.cloud/resource-deployment-id")]
    [InlineData("vpole.cloud/isolation-scope-id")]
    [InlineData("vpole.cloud/function-revision-id")]
    public async Task Object_that_the_finished_revision_does_not_own_is_not_deleted(string label)
    {
        var api = CreateApi(Retired, Active);
        api.Modify<V1Deployment>(Namespace, Name(Retired), item => item.Metadata.Labels[label] = "another");
        api.Modify<V1Service>(Namespace, $"{Name(Retired)}-agent", item => item.Metadata.Labels[label] = "another");

        await ApplyAsync(api, Retired, Active);

        AssertObjects(api, Retired, Active);
    }

    [Fact]
    public async Task Failed_deletion_does_not_fail_the_deployment_and_is_repeated_by_the_next_apply()
    {
        var api = CreateApi(Retired, Failed, Active);
        api.Fail(request => request.Is("delete", "deployments", Name(Retired)), HttpStatusCode.InternalServerError);

        await ApplyAsync(api, Retired, Failed, Active);

        Assert.NotNull(api.Get<V1Deployment>(Namespace, Name(Retired)));
        Assert.Null(api.Get<V1Deployment>(Namespace, Name(Failed)));

        await ApplyAsync(api, Retired, Failed, Active);

        AssertObjects(api, Active);
    }

    [Theory]
    [InlineData("deployments")]
    [InlineData("services")]
    public async Task Unreadable_objects_do_not_fail_the_deployment(string resource)
    {
        var api = CreateApi(Retired, Active);
        api.Fail(request => request.Is("list", resource), HttpStatusCode.ServiceUnavailable);

        await ApplyAsync(api, Retired, Active);
        await ApplyAsync(api, Retired, Active);

        AssertObjects(api, Active);
    }

    [Fact]
    public async Task Object_recreated_after_it_was_listed_is_not_deleted()
    {
        var api = CreateApi(Retired, Active);
        var gate = api.Gate(request => request.Is("delete", "deployments", Name(Retired)));

        var apply = ApplyAsync(api, Retired, Active);
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        api.Delete<V1Deployment>(Namespace, Name(Retired));
        api.Seed(InKubernetes(Retired).ToDeployment());
        gate.Release();
        await apply;

        Assert.NotNull(api.Get<V1Deployment>(Namespace, Name(Retired)));
    }

    [Fact]
    public async Task Revisions_are_not_loaded_when_only_current_ones_have_objects()
    {
        var api = CreateApi(Active, Pending);

        var result = await Adapter(api, () => throw new XunitException("No revisions should be loaded."))
            .ApplyAsync(Context());

        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(result);
        AssertObjects(api, Active, Pending);
    }

    private static async Task ApplyAsync(FakeKubernetesApi api, params FunctionRevision[] stored) =>
        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(
            await Adapter(api, () => stored).ApplyAsync(Context()));

    private static IResourceDeploymentAdapter
        Adapter(FakeKubernetesApi api, Func<IReadOnlyList<FunctionRevision>> loadRevisions) =>
        new FunctionResourceDeploymentAdapter(
            (
                _, _,
                _) => Task.FromResult<FunctionApp?>(App),
            (_, _) => throw new XunitException("Only deletion loads every revision in the adapter."),
            (_, _) => Task.FromResult(new FunctionAppRevisionReferences(null, null, null)),
            null!,
            new FunctionFinishedRevisionCleanup(
                (_, _) => Task.FromResult(loadRevisions()),
                new FixedKubernetesClientProvider(api.CreateClient()),
                NullLogger<FunctionFinishedRevisionCleanup>.Instance),
            (_, _) => Task.FromResult<ReconcileResourceIngressPolicyOutcome>(new ResourceIngressPolicyApplied()),
            (_, _) => throw new XunitException("Only egress needs the telemetry destinations."),
            NullLogger<FunctionResourceDeploymentAdapter>.Instance);

    private static void AssertObjects(FakeKubernetesApi api, params FunctionRevision[] revisions)
    {
        Assert.Equal(
            revisions.Select(Name).Order(StringComparer.Ordinal),
            api.List<V1Deployment>(Namespace).Select(item => item.Metadata.Name).Order(StringComparer.Ordinal));
        Assert.Equal(
            revisions.Select(revision => $"{Name(revision)}-agent").Order(StringComparer.Ordinal),
            api.List<V1Service>(Namespace).Select(item => item.Metadata.Name).Order(StringComparer.Ordinal));
    }

    private static FakeKubernetesApi CreateApi(params FunctionRevision[] revisions)
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        foreach (var revision in revisions.Select(InKubernetes))
        {
            api.Seed(revision.ToDeployment());
            api.Seed(revision.ToService());
        }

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
                "tenant-1",
                AppId,
                number,
                Spec().ToRevisionSpec(),
                Now) with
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
                Now)
            .FunctionApp with
        {
            Id = AppId,
            ActiveRevisionId = "507f1f77bcf86cd799439004",
            PendingRevisionId = "507f1f77bcf86cd799439005",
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
}
