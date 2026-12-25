// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using k8s.Models;
using MongoDB.Bson;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Postgres.Application.Kubernetes;
using Pole.Features.Postgres.Application.ManagedDatabases;
using Pole.Features.Postgres.Domain;
using Pole.Features.PrivateAccess.Contracts;
using Pole.Features.PrivateAccess.Runtime;
using Pole.Features.ResourceConnections.Application.Kubernetes;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Application.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.SeaweedFS.Application.Kubernetes;
using Pole.Features.WebServices.Application.Kubernetes;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

/// <summary>
///     A policy that selects a label which nobody writes opens or closes access without an error. Every selector must be
///     part of what the writer of the pods or of the namespace produces.
/// </summary>
public sealed class PolicySelectorWriterTests
{
    private static readonly string TenantId = Id();
    private static readonly RuntimeCell Cell = CreateCell("pole-first");
    private static readonly RuntimeCell OtherCell = CreateCell("pole-second");
    private static readonly WorkloadIdentityLabels Pod = Workload(Cell);
    private static readonly WorkloadIdentityLabels OtherPod = Workload(OtherCell);

    public static TheoryData<string> IngressPurposes => new(IngressDefinitions.Select(item => item.Purpose));

    private static ImmutableList<ResourceIngressPolicyDefinition> IngressDefinitions =>
    [
        WebServiceIngressPolicyDefinitions.Public,
        FunctionIngressPolicyDefinition.Gateway,
        PostgresIngressPolicyDefinitions.Replication,
        PostgresIngressPolicyDefinitions.Operator,
        .. SeaweedFSIngress.Definitions,
    ];

    [Theory]
    [MemberData(nameof(IngressPurposes))]
    public void Ingress_policy_selects_labels_of_the_workload(string purpose)
    {
        var definition = IngressDefinitions.Single(item => item.Purpose == purpose);
        var request = new ResourceIngressPolicyRequest(
            Pod.TenantId,
            definition.ResourceType,
            Pod.ResourceId,
            Pod.ResourceDeploymentId,
            Pod.RuntimeCellId,
            Pod.DeploymentTargetId,
            Cell.KubernetesNamespace,
            purpose,
            1,
            1,
            [NetworkPort.Create(8080)]);

        AssertWritten(definition.DestinationPodLabels(request), Pod.ToDictionary());
        var configured = new ResourceIngressPolicyTargetSources(
            new Dictionary<string, ResourceIngressPolicyNetworkSource?>());
        if (definition.ResolveSource(request, configured) is ResourceIngressPolicyPodSource source)
            AssertWritten(source.PodLabels, Pod.ToDictionary());
    }

    [Fact]
    public void Egress_policy_selects_labels_of_the_workload()
    {
        var policy = ResourceEgressPolicyManifestBuilder.Build(
            new ResourcePolicyIdentity(
                Pod.TenantId,
                ResourceTypeId.Create("pole/postgres"),
                Pod.ResourceId,
                Pod.ResourceDeploymentId,
                Pod.RuntimeCellId,
                Pod.DeploymentTargetId,
                Cell.KubernetesNamespace,
                1,
                1),
            ResourceEgressRules.None with { PeerTcpPorts = [NetworkPort.Create(5432)] },
            new DeploymentTargetNetworkDestinationsDto(
                ImmutableDictionary<string, DeploymentTargetNetworkDestinationDto>.Empty));

        AssertWritten(policy.Spec.PodSelector.MatchLabels, Pod.ToDictionary());
        AssertWritten(
            Assert.Single(Assert.Single(policy.Spec.Egress).To).PodSelector.MatchLabels,
            Pod.ToDictionary());
    }

    [Fact]
    public void Connection_policies_select_labels_of_both_workloads_and_namespaces()
    {
        var snapshot = ConnectionTargetSnapshot.Create(
            Pod.DeploymentTargetId,
            OtherPod.ResourceDeploymentId,
            OtherPod.RuntimeCellId,
            OtherCell.KubernetesNamespace,
            "cache-svc",
            6379,
            6379,
            new ConnectionSourcePlacement(Pod.ResourceDeploymentId, Pod.RuntimeCellId, Cell.KubernetesNamespace));
        var connection = ResourceConnectionFactory.Create(
            Id(),
            TenantId,
            "orders-cache",
            ResourceTypeId.Create("pole/web-service"),
            Pod.ResourceId,
            Pod.ResourceGroupId,
            ResourceTypeId.Create("pole/redis"),
            OtherPod.ResourceId,
            OtherPod.ResourceGroupId,
            "redis",
            snapshot);

        var ingress = ResourceConnectionPolicyManifestBuilder.Build(connection, snapshot);
        AssertWritten(ingress.Spec.PodSelector.MatchLabels, OtherPod.ToDictionary());
        AssertPeer(Assert.Single(Assert.Single(ingress.Spec.Ingress).FromProperty), Pod.ToDictionary(), Cell);

        var egress = ResourceConnectionPolicyManifestBuilder.BuildEgress(connection, snapshot);
        AssertWritten(egress.Spec.PodSelector.MatchLabels, Pod.ToDictionary());
        AssertPeer(Assert.Single(Assert.Single(egress.Spec.Egress).To), OtherPod.ToDictionary(), OtherCell);
    }

    [Fact]
    public void Managed_database_policies_select_labels_of_both_workloads_and_namespaces()
    {
        var claim = PostgresManagedDatabase.Create(
            TenantId,
            OtherPod.ResourceId,
            new PostgresDatabaseOwner("pole/seaweedfs", Pod.ResourceId),
            new PostgresDatabaseSource(
                Pod.ResourceGroupId,
                Pod.IsolationScopeId,
                OtherPod.DeploymentTargetId,
                "filer"),
            new PostgresDatabaseTarget(
                OtherPod.ResourceDeploymentId,
                OtherPod.DeploymentTargetId,
                OtherPod.RuntimeCellId,
                OtherCell.KubernetesNamespace),
            Id(),
            DateTime.UtcNow);
        var source = new ResourceDeploymentRuntimePlacementDto(
            Pod.ResourceDeploymentId,
            Pod.ResourceId,
            Pod.RuntimeCellId,
            Pod.DeploymentTargetId,
            Cell.KubernetesNamespace,
            DeploymentRevision: 1,
            DesiredGeneration: 1,
            new ResourceDeploymentComputeConfiguration(
                Id(),
                Pod.DeploymentTargetId,
                "Default",
                new ResourceDeploymentComputeResourceValues(250, 256),
                new ResourceDeploymentComputeResourceValues(1000, 1024),
                ComputeArchitecture.Any,
                [],
                [],
                [],
                [],
                [],
                RuntimeClassName: null),
            ResourceDeploymentStatus.Applied,
            ResourceDeploymentDesiredOperation.Apply,
            Pod.IsolationScopeId,
            ServesAppliedGeneration: true);

        var ingress = PostgresManagedDatabaseManifests.networkPolicy(claim, [source]);
        AssertWritten(ingress.Spec.PodSelector.MatchLabels, OtherPod.ToDictionary());
        AssertPeer(Assert.Single(Assert.Single(ingress.Spec.Ingress).FromProperty), Pod.ToDictionary(), Cell);

        var egress = PostgresManagedDatabaseManifests.egressPolicy(claim, source);
        AssertWritten(egress.Spec.PodSelector.MatchLabels, Pod.ToDictionary());
        AssertPeer(Assert.Single(Assert.Single(egress.Spec.Egress).To), OtherPod.ToDictionary(), OtherCell);

        AssertWritten(
            PostgresManagedDatabaseProbeManifests.policy(claim).Spec.PodSelector.MatchLabels,
            OtherPod.ToDictionary());
    }

    [Fact]
    public void Gateway_policies_select_labels_of_the_gateway_the_workload_and_both_namespaces()
    {
        var identity = new PrivateAccessGatewayIdentity(TenantId, Pod.DeploymentTargetId, Id(), 1, 1);
        var endpoint = new PrivateAccessGatewayEndpoint(
            "postgres",
            Pod.RuntimeCellId,
            Pod.ResourceDeploymentId,
            Cell.KubernetesNamespace,
            "database",
            NetworkPort.Create(5432),
            NetworkPort.Create(5432));
        var gatewayPod = PrivateAccessGatewayManifest.Labels(identity);

        var ingress = PrivateAccessGatewayManifest.BuildDestinationIngress(identity, endpoint);
        AssertWritten(ingress.Spec.PodSelector.MatchLabels, Pod.ToDictionary());
        var gateway = Assert.Single(Assert.Single(ingress.Spec.Ingress).FromProperty);
        AssertWritten(gateway.PodSelector.MatchLabels, gatewayPod);
        AssertWritten(
            gateway.NamespaceSelector.MatchLabels,
            PrivateAccessGatewayManifest.BuildNamespace(identity).Metadata.Labels);

        var egress = PrivateAccessGatewayManifest.BuildGatewayEgress(
            identity,
            [endpoint],
            new PrivateAccessGatewaySettings(
                "pole/gateway:test",
                new Uri("https://broker.example:9444"),
                [IPAddress.Parse("192.0.2.8")]));
        AssertWritten(egress.Spec.PodSelector.MatchLabels, gatewayPod);
        AssertPeer(Assert.Single(egress.Spec.Egress[0].To), Pod.ToDictionary(), Cell);
    }

    private static void AssertPeer(
        V1NetworkPolicyPeer peer,
        IDictionary<string, string> podLabels,
        RuntimeCell cell)
    {
        AssertWritten(peer.PodSelector.MatchLabels, podLabels);
        AssertWritten(
            peer.NamespaceSelector.MatchLabels,
            RuntimeCellNamespaceManifestBuilder.Build(cell).Metadata.Labels);
    }

    // Kubernetes and operators write the keys outside the prefix.
    private static void AssertWritten(
        IEnumerable<KeyValuePair<string, string>> selector,
        IDictionary<string, string> written)
    {
        var own = selector.Where(pair => pair.Key.StartsWith(PoleMetadataKeys.Prefix, StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(own);
        Assert.All(
            own,
            pair => Assert.True(
                written.TryGetValue(pair.Key, out var value) && value == pair.Value,
                $"Nobody writes {pair.Key}={pair.Value}."));
    }

    private static WorkloadIdentityLabels Workload(RuntimeCell cell) => new(
        cell.TenantId,
        cell.ResourceGroupId,
        cell.IsolationScopeId,
        cell.Id,
        cell.DeploymentTargetId,
        "Workload",
        Id(),
        Id());

    private static RuntimeCell CreateCell(string namespaceName) => RuntimeCellFactory.Create(
        TenantId,
        Id(),
        Id(),
        Id(),
        namespaceName,
        new RuntimeCellFactory.CreateOptions(Id(), new DateTime(2026, 7, 27, 10, 0, 0, DateTimeKind.Utc)));

    private static string Id() => ObjectId.GenerateNewId().ToString();
}
