// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Nodes;
using Pole.Features.SeaweedFS.Application.Kubernetes;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Tests.Infrastructure;
using Pole.Workloads;
using Xunit;
using static Pole.Features.SeaweedFS.Tests.Infrastructure.SeaweedFSKubernetesScenario;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class SeaweedFSDeploymentObserverTests
{
    [Fact]
    public async Task Missing_and_inactive_instances_and_clusters_are_unavailable()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        Assert.Equal("ResourceNotFound", await UnavailableAsync(scenario));
        Assert.Single(scenario.Api.Requests);

        scenario.Instance = scenario.Instance.BeginDeletion(Now, TimeSpan.FromDays(1));
        Assert.Equal("ResourceNotFound", await UnavailableAsync(scenario));
        scenario.Deployment = scenario.Deployment with { TenantId = Id() };
        Assert.Equal("ResourceNotFound", await UnavailableAsync(scenario));
        // Only the active instance was looked up on its target.
        Assert.Single(scenario.Api.Requests);
    }

    [Fact]
    public async Task A_cluster_without_status_waits_for_the_operator()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        AddCluster(scenario, 1);
        scenario.Modify("seaweeds", scenario.Name, cluster => cluster.Remove("status"));
        Assert.Equal("WaitingForOperator", await UnavailableAsync(scenario));
    }

    [Theory]
    [InlineData(SeaweedFSMode.SingleNode, false, 1, 0, 4)]
    [InlineData(SeaweedFSMode.Replicated, false, 3, 3, 15)]
    [InlineData(SeaweedFSMode.Replicated, true, 3, 0, 12)]
    public async Task Ready_counts_every_component_and_only_dedicated_metadata(
        SeaweedFSMode mode,
        bool existing,
        int replicas,
        int metadata,
        int total)
    {
        using var scenario = new SeaweedFSKubernetesScenario(
            mode,
            existing ? new ExistingPostgresSeaweedFSMetadata(Id()) : null);
        AddCluster(scenario, replicas);
        if (metadata > 0)
            AddMetadata(scenario, metadata);

        var observed = await ObserveAsync(scenario);

        Assert.True(observed.Ready && observed.RolloutCurrent);
        Assert.Equal(
            (total, total, total, total),
            (observed.DesiredReplicas, observed.CurrentReplicas, observed.UpdatedReplicas, observed.ReadyReplicas));
    }

    [Fact]
    public async Task Missing_replicas_and_metadata_are_not_ready()
    {
        using var scenario = new SeaweedFSKubernetesScenario(SeaweedFSMode.Replicated);
        AddCluster(scenario, 3);
        var withoutMetadata = await ObserveAsync(scenario);
        Assert.Equal(
            (false, 15, 12),
            (withoutMetadata.Ready, withoutMetadata.DesiredReplicas, withoutMetadata.ReadyReplicas));

        AddMetadata(scenario, 3);
        scenario.Modify("seaweeds", scenario.Name, cluster => cluster["status"]!["filer"]!["readyReplicas"] = 2);
        var degraded = await ObserveAsync(scenario);
        Assert.Equal((false, 15, 14), (degraded.Ready, degraded.CurrentReplicas, degraded.ReadyReplicas));
    }

    [Fact]
    public async Task Full_replicas_are_not_ready_before_the_operator_reports_the_cluster_ready()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        AddCluster(scenario, 1, operatorReady: false);
        var observed = await ObserveAsync(scenario);
        Assert.Equal((false, true, 4), (observed.Ready, observed.RolloutCurrent, observed.ReadyReplicas));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unobserved_or_older_generation_is_not_current(bool operatorIsBehind)
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        AddCluster(scenario, 1);
        if (operatorIsBehind)
            scenario.Modify("seaweeds", scenario.Name, cluster => cluster["status"]!["observedGeneration"] = 0);
        else
            scenario.Deployment = scenario.Deployment with { DesiredGeneration = 4 };

        var observed = await ObserveAsync(scenario);

        Assert.Equal(
            (false, false, 4, 0),
            (observed.Ready, observed.RolloutCurrent, observed.CurrentReplicas, observed.UpdatedReplicas));
    }

    /// <summary>A cluster at generation 1 that the operator has observed, with every component at the given size.</summary>
    private static void AddCluster(
        SeaweedFSKubernetesScenario scenario,
        int replicas,
        bool operatorReady = true) => scenario.AddOwned(
        "seaweeds",
        scenario.Name,
        configure: cluster =>
        {
            cluster["metadata"]!["annotations"] = new JsonObject { ["vpole.cloud/desired-generation"] = "3" };
            var status = new JsonObject
            {
                ["observedGeneration"] = 1,
                ["conditions"] = new JsonArray(
                    new JsonObject { ["type"] = "Ready", ["status"] = operatorReady ? "True" : "False" })
            };
            foreach (var component in new[] { "master", "volume", "filer", "s3" })
                status[component] = new JsonObject { ["replicas"] = replicas, ["readyReplicas"] = replicas };
            cluster["status"] = status;
        });

    private static void AddMetadata(SeaweedFSKubernetesScenario scenario, int instances) => scenario.AddOwned(
        "clusters",
        $"{scenario.Name}-metadata",
        configure: cluster => cluster["status"] = new JsonObject
        {
            ["instances"] = instances, ["readyInstances"] = instances
        });

    private static Task<WorkloadObservation> RawAsync(SeaweedFSKubernetesScenario scenario) =>
        new SeaweedFSDeploymentObserver(scenario.LoadInstance, scenario.Clients).ObserveAsync(scenario.Deployment);

    private static async Task<ObservedWorkload> ObserveAsync(SeaweedFSKubernetesScenario scenario) =>
        Assert.IsType<ObservedWorkload>(await RawAsync(scenario));

    private static async Task<string> UnavailableAsync(SeaweedFSKubernetesScenario scenario) =>
        Assert.IsType<UnavailableWorkloadObservation>(await RawAsync(scenario)).Reason;
}
