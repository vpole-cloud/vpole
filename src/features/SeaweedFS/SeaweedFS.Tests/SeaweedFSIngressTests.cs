// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Kubernetes;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Tests.Infrastructure;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class SeaweedFSIngressTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Policies_match_their_registered_definitions_and_the_deployment(bool dedicatedMetadata)
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        Assert.True(await scenario.IngressPolicies.ApplyAsync(scenario.Deployment, dedicatedMetadata, false, default));

        Assert.Equal(
            dedicatedMetadata
                ? ["seaweedfs-internal", "seaweedfs-operator", "seaweedfs-metadata"]
                : ["seaweedfs-internal", "seaweedfs-operator"],
            scenario.IngressRequests.Select(request => request.Purpose));
        Assert.All(
            scenario.IngressRequests,
            request =>
            {
                var definition = Definition(request.Purpose);
                Assert.Equal(SeaweedFSResourceDeployment.ResourceType, definition.ResourceType);
                Assert.True(definition.AllowsPorts(request.AllowedTcpPorts));
                Assert.False(definition.AllowsPorts(request.AllowedTcpPorts.Add(NetworkPort.Create(22))));
                Assert.DoesNotContain(
                    SeaweedFSMetrics.Endpoints,
                    metrics => request.AllowedTcpPorts.Contains(NetworkPort.Create(metrics.Port)));
                Assert.Equal(
                    (scenario.Deployment.Id, scenario.Deployment.DesiredGeneration,
                        SeaweedFSKubernetesScenario.Namespace),
                    (request.ResourceDeploymentId, request.DeploymentDesiredGeneration, request.KubernetesNamespace));
            });
    }

    [Theory]
    [InlineData(SeaweedFSMode.SingleNode, false)]
    [InlineData(SeaweedFSMode.Replicated, true)]
    public async Task Egress_reaches_own_components_and_the_Kubernetes_API_only_for_dedicated_metadata(
        SeaweedFSMode mode,
        bool needsKubernetesApi)
    {
        using var scenario = new SeaweedFSKubernetesScenario(mode);

        var rules = await scenario.Adapter.ResolveEgressAsync(scenario.Context);

        await scenario.IngressPolicies.ApplyAsync(scenario.Deployment, needsKubernetesApi, false, default);
        Assert.Equal(
            scenario.IngressRequests.Single(request => request.Purpose == "seaweedfs-internal").AllowedTcpPorts,
            rules.PeerTcpPorts);
        Assert.Equal(needsKubernetesApi ? ["kubernetes-api"] : [], rules.RequiredDestinations);
        Assert.Empty(rules.OptionalDestinations);
    }

    [Fact]
    public async Task Egress_with_external_metadata_does_not_reach_the_Kubernetes_API()
    {
        using var scenario = new SeaweedFSKubernetesScenario(
            SeaweedFSMode.Replicated,
            new ExistingPostgresSeaweedFSMetadata(SeaweedFSKubernetesScenario.Id()));

        var rules = await scenario.Adapter.ResolveEgressAsync(scenario.Context);

        Assert.Empty(rules.RequiredDestinations);
        Assert.Empty(rules.OptionalDestinations);
    }

    [Fact]
    public async Task Egress_of_a_deleted_instance_does_not_require_a_destination()
    {
        using var scenario = new SeaweedFSKubernetesScenario(SeaweedFSMode.Replicated);
        scenario.Instance = scenario.Instance.BeginDeletion(SeaweedFSKubernetesScenario.Now, TimeSpan.FromDays(7));

        var rules = await scenario.Adapter.ResolveEgressAsync(scenario.Context);

        Assert.Empty(rules.RequiredDestinations);
        Assert.Equal(["kubernetes-api"], rules.OptionalDestinations);
    }

    [Fact]
    public async Task Cleanup_closes_every_port_and_the_first_rejection_stops_the_sequence()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        Assert.True(await scenario.IngressPolicies.ApplyAsync(scenario.Deployment, true, true, default));
        Assert.Equal(3, scenario.IngressRequests.Count);
        Assert.All(scenario.IngressRequests, request => Assert.Empty(request.AllowedTcpPorts));

        scenario.IngressRequests.Clear();
        scenario.Ingress = _ => new ResourceIngressPolicySourceUnavailable();
        Assert.False(await scenario.IngressPolicies.ApplyAsync(scenario.Deployment, true, false, default));
        Assert.Single(scenario.IngressRequests);
    }

    [Fact]
    public async Task Internal_traffic_is_limited_to_this_deployment_and_operators_use_named_target_sources()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        await scenario.IngressPolicies.ApplyAsync(scenario.Deployment, true, false, default);
        var request = scenario.IngressRequests[0];
        var labels = ImmutableDictionary<string, string>.Empty
            .Add("vpole.cloud/tenant-id", request.TenantId)
            .Add("vpole.cloud/runtime-cell-id", request.RuntimeCellId)
            .Add("vpole.cloud/resource-deployment-id", request.ResourceDeploymentId);
        var seaweedOperator = new ResourceIngressPolicyPodSource("seaweed-operator", labels);
        var postgresOperator = new ResourceIngressPolicyPodSource("postgres-operator", labels);
        var sources = new ResourceIngressPolicyTargetSources(
            new Dictionary<string, ResourceIngressPolicyNetworkSource?>
            {
                ["seaweedfs/operator"] = seaweedOperator, ["postgres/operator"] = postgresOperator
            });

        var source = Assert.IsType<ResourceIngressPolicyPodSource>(Resolve("seaweedfs-internal").Source);
        Assert.Equal(SeaweedFSKubernetesScenario.Namespace, source.Namespace);
        Assert.Equal(labels, source.PodLabels);
        Assert.Same(seaweedOperator, Resolve("seaweedfs-operator").Source);
        Assert.Same(postgresOperator, Resolve("seaweedfs-metadata").Source);

        (ImmutableDictionary<string, string> Labels, ResourceIngressPolicyNetworkSource? Source) Resolve(string purpose)
        {
            var definition = Definition(purpose);
            Assert.Equal(labels, definition.DestinationPodLabels(request));
            return (definition.DestinationPodLabels(request), definition.ResolveSource(request, sources));
        }
    }

    private static ResourceIngressPolicyDefinition Definition(string purpose) =>
        SeaweedFSIngress.Definitions.Single(definition => definition.Purpose == purpose);
}
