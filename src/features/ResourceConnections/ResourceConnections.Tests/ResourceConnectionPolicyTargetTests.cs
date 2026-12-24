// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using k8s;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Kubernetes;
using Pole.Features.ResourceConnections.Application.Recovery;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Testing.Kubernetes;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.ResourceConnections.Tests;

public sealed class ResourceConnectionPolicyTargetTests
{
    [Fact]
    public async Task Apply_OpensEgressForEverySourceAndIngressAtTheDestination()
    {
        using var fixture = new Fixture();

        await fixture.ApplyAsync();

        Assert.Equal(
            [
                $"destination-namespace/pole-connection-{fixture.Connection.Id}",
                fixture.EgressKey("other-source-namespace", "other-source-deployment"),
                fixture.EgressKey("source-namespace", "source-deployment"),
            ],
            fixture.PolicyKeys);
        Assert.Equal("destination-namespace", fixture.Writes.Last().Namespace);
    }

    [Theory]
    [InlineData("source-namespace")]
    [InlineData("destination-namespace")]
    public async Task PausedOldCreate_AfterDeleteAndTombstone_IsCompensatedByExactUidAndVersion(string pausedNamespace)
    {
        using var fixture = new Fixture();
        var gate = fixture.Api.Gate(request =>
            request.Is("create", "networkpolicies") && request.Namespace == pausedNamespace);
        var delayed = fixture.Target.ApplyAsync(fixture.Connection, fixture.Snapshot);
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));

        fixture.Purge();
        Assert.IsType<ResourceConnectionPolicySucceeded>(
            (await fixture.Target.DeleteTombstoneAsync(fixture.Tombstone!, fixture.Snapshot)).Value);
        Assert.Empty(fixture.PolicyKeys);

        gate.Release();
        Assert.IsType<ResourceConnectionPolicyDesiredStateChanged>((await delayed).Value);
        Assert.Empty(fixture.PolicyKeys);
        AssertFenced(fixture.Writes.Last());
    }

    [Fact]
    public async Task TombstoneRecovery_RemovesPoliciesWrittenAfterPublicConnectionWasPurged()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.Purge();

        var result = await fixture.Target.DeleteTombstoneAsync(fixture.Tombstone!, fixture.Snapshot);

        Assert.IsType<ResourceConnectionPolicySucceeded>(result.Value);
        Assert.Empty(fixture.PolicyKeys);
        Assert.All(fixture.Writes.Where(request => request.Verb == "delete"), AssertFenced);
    }

    [Theory]
    [InlineData("source-namespace")]
    [InlineData("destination-namespace")]
    public async Task AppliedPolicyRead_DetectsMissingOrDriftedManifestAndRepairsIt(string driftedNamespace)
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        var written = fixture.Writes.Count;
        await fixture.ApplyAsync();
        Assert.Equal(written, fixture.Writes.Count);
        var name = Assert.Single(fixture.Api.List<V1NetworkPolicy>(driftedNamespace)).Metadata.Name;

        foreach (var drift in new Action<V1NetworkPolicyPort>[] { port => port.Port = 9090, port => port.EndPort = 9090 })
        {
            fixture.Api.Modify<V1NetworkPolicy>(driftedNamespace, name, policy => drift(Port(policy)));
            await fixture.ApplyAsync();
            var repaired = Port(fixture.Api.Get<V1NetworkPolicy>(driftedNamespace, name)!);
            Assert.Equal("8080", repaired.Port.Value);
            Assert.Null(repaired.EndPort);
        }

        fixture.Api.Delete<V1NetworkPolicy>(driftedNamespace, name);
        await fixture.ApplyAsync();
        Assert.NotNull(fixture.Api.Get<V1NetworkPolicy>(driftedNamespace, name));
        Assert.Equal(written + 3, fixture.Writes.Count);
    }

    [Fact]
    public async Task RemovedSource_LosesItsEgressPolicy()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        var remaining = fixture.Snapshot with { Sources = [fixture.Snapshot.Sources[0]] };
        fixture.ConnectionInStore = fixture.Connection.RefreshResolvedTargets([remaining]);

        Assert.IsType<ResourceConnectionPolicySucceeded>(
            (await fixture.Target.ApplyAsync(fixture.ConnectionInStore, remaining)).Value);

        var source = remaining.Sources[0];
        Assert.Equal(
            [
                $"destination-namespace/pole-connection-{fixture.Connection.Id}",
                fixture.EgressKey(source.Namespace, source.ResourceDeploymentId),
            ],
            fixture.PolicyKeys);
    }

    [Fact]
    public async Task MovedDestination_KeepsTheNewEgressWhenTheOldLocationIsCleaned()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        var movedSnapshot = fixture.Snapshot with
        {
            DestinationRuntimeCellId = "new-destination-cell",
            DestinationNamespace = "new-destination-namespace",
        };
        var moved = fixture.Connection.RefreshResolvedTargets([movedSnapshot]);
        fixture.ConnectionInStore = moved;

        Assert.IsType<ResourceConnectionPolicySucceeded>(
            (await fixture.Target.ApplyAsync(moved, movedSnapshot)).Value);
        Assert.IsType<ResourceConnectionPolicySucceeded>(
            (await fixture.Target.DeleteAsync(moved, fixture.Snapshot)).Value);

        Assert.Equal(
            [
                $"new-destination-namespace/pole-connection-{fixture.Connection.Id}",
                fixture.EgressKey("other-source-namespace", "other-source-deployment"),
                fixture.EgressKey("source-namespace", "source-deployment"),
            ],
            fixture.PolicyKeys);
        Assert.All(
            fixture.Api.List<V1NetworkPolicy>().Where(policy => policy.Spec.Egress is not null),
            policy => Assert.Equal(
                "new-destination-cell",
                policy.Spec.Egress[0].To[0].NamespaceSelector.MatchLabels["pole.io/runtime-cell-id"]));
    }

    [Fact]
    public async Task ForeignEgressPolicyWithTheReservedName_IsNeverReplacedOrDeleted()
    {
        using var fixture = new Fixture();
        var name = ResourceConnectionPolicyManifestBuilder.EgressPolicyName(fixture.Connection.Id, "source-deployment");
        fixture.Api.Seed(
            new V1NetworkPolicy
            {
                ApiVersion = "networking.k8s.io/v1",
                Kind = "NetworkPolicy",
                Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = "source-namespace" },
                Spec = new V1NetworkPolicySpec { PodSelector = new V1LabelSelector(), PolicyTypes = ["Egress"] },
            });

        var applied = await fixture.Target.ApplyAsync(fixture.Connection, fixture.Snapshot);
        fixture.Purge();
        await fixture.Target.DeleteTombstoneAsync(fixture.Tombstone!, fixture.Snapshot);

        Assert.IsType<ResourceConnectionPolicyOwnershipConflict>(applied.Value);
        Assert.Null(fixture.Api.Get<V1NetworkPolicy>("source-namespace", name)!.Metadata.Labels);
    }

    [Fact]
    public async Task TargetUnavailableBaseline_PreservesTargetFailureReason()
    {
        using var fixture = new Fixture();
        fixture.BaselineOutcome = new RuntimeCellIngressBaselineTargetDisabled(
            fixture.Snapshot.DestinationRuntimeCellId);

        var result = await fixture.Target.ApplyAsync(fixture.Connection, fixture.Snapshot);

        Assert.IsType<ResourceConnectionPolicyTargetUnavailable>(result.Value);
        Assert.Empty(fixture.Writes);
    }

    [Fact]
    public async Task BaselineNotReady_PreservesBaselineFailureReason()
    {
        using var fixture = new Fixture();
        fixture.BaselineOutcome = new RuntimeCellIngressBaselineNotReady(fixture.Snapshot.DestinationRuntimeCellId);

        var result = await fixture.Target.ApplyAsync(fixture.Connection, fixture.Snapshot);

        Assert.IsType<ResourceConnectionPolicyBaselineUnavailable>(result.Value);
        Assert.Empty(fixture.Writes);
    }

    [Fact]
    public async Task CompletedRetiredLocation_StillDeletesLateOldPolicies()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        var movedSnapshot = fixture.Snapshot with
        {
            DestinationRuntimeCellId = "new-destination-cell",
            DestinationNamespace = "new-destination-namespace",
        };
        var moved = fixture.Connection.RefreshResolvedTargets([movedSnapshot]);
        var completed = Assert.IsType<ConnectionCleanupRecorded>(
                moved.RecordCleanupCompleted(fixture.Snapshot.PolicyLocation, moved.Generation, DateTime.UtcNow).Value)
            .Connection;
        fixture.ConnectionInStore = completed;

        var deleted = await fixture.Target.DeleteAsync(completed, fixture.Snapshot);

        Assert.IsType<ResourceConnectionPolicySucceeded>(deleted.Value);
        Assert.Empty(fixture.PolicyKeys);
        Assert.All(fixture.Writes.Where(request => request.Verb == "delete"), AssertFenced);
    }

    private static V1NetworkPolicyPort Port(V1NetworkPolicy policy) =>
        policy.Spec.Ingress?.FirstOrDefault()?.Ports[0] ?? policy.Spec.Egress[0].Ports[0];

    private static void AssertFenced(FakeKubernetesRequest request)
    {
        Assert.Equal("delete", request.Verb);
        var preconditions = request.Json!["preconditions"]!;
        Assert.False(string.IsNullOrEmpty(preconditions["uid"]!.GetValue<string>()));
        Assert.False(string.IsNullOrEmpty(preconditions["resourceVersion"]!.GetValue<string>()));
    }

    private sealed class Fixture : IDisposable
    {
        public readonly FakeKubernetesApi Api = new FakeKubernetesApi()
            .AddNamespace("destination-namespace")
            .AddNamespace("new-destination-namespace")
            .AddNamespace("source-namespace")
            .AddNamespace("other-source-namespace");

        public readonly ResourceConnection Connection;
        public readonly ConnectionTargetSnapshot Snapshot;
        private readonly Kubernetes client;
        private readonly ServiceProvider services;

        public EnsureRuntimeCellIngressBaselineOutcome BaselineOutcome = new RuntimeCellIngressBaselineReady();

        public ResourceConnection? ConnectionInStore;
        public ResourceConnectionCleanupTombstone? Tombstone;

        public Fixture()
        {
            Snapshot = ConnectionTargetSnapshot.Create(
                "target",
                "destination-deployment",
                "destination-cell",
                "destination-namespace",
                "receiver-svc",
                80,
                8080,
                [
                    new ConnectionSourcePlacement("source-deployment", "source-cell", "source-namespace"),
                    new ConnectionSourcePlacement(
                        "other-source-deployment",
                        "other-source-cell",
                        "other-source-namespace"),
                ]);
            Connection = ResourceConnectionFactory.Create(
                ObjectId.GenerateNewId().ToString(),
                "tenant",
                "caller-to-receiver",
                ResourceTypeId.Create("pole/web-service"),
                ObjectId.GenerateNewId().ToString(),
                "source-group",
                ResourceTypeId.Create("pole/web-service"),
                ObjectId.GenerateNewId().ToString(),
                "destination-group",
                "http",
                [Snapshot]);
            ConnectionInStore = Connection;
            client = Api.CreateClient();
            var collection = new ServiceCollection();
            collection.AddResourceConnectionsFeature();
            collection.AddSingleton<IKubernetesClientProvider>(new FixedKubernetesClientProvider(client));
            collection.AddScoped<EnsureRuntimeCellIngressBaseline>(_ =>
                (request, ct) => Task.FromResult(BaselineOutcome));
            collection.AddScoped<LoadResourceConnection>(_ => (
                tenantId, connectionId,
                ct) => Task.FromResult<ResourceConnection?>(ConnectionInStore));
            collection.AddScoped<LoadResourceConnectionTombstone>(_ => (
                tenantId, connectionId,
                ct) => Task.FromResult(Tombstone));
            services = collection.BuildServiceProvider();
        }

        public IResourceConnectionPolicyTarget Target => services.GetRequiredService<IResourceConnectionPolicyTarget>();

        public ImmutableList<FakeKubernetesRequest> Writes =>
            [.. Api.Requests.Where(request => request.Verb is not ("get" or "list"))];

        public IEnumerable<string> PolicyKeys => Api.List<V1NetworkPolicy>()
            .Select(policy => $"{policy.Metadata.NamespaceProperty}/{policy.Metadata.Name}")
            .Order(StringComparer.Ordinal);

        public string EgressKey(string sourceNamespace, string sourceDeployment) =>
            $"{sourceNamespace}/{ResourceConnectionPolicyManifestBuilder.EgressPolicyName(Connection.Id, sourceDeployment)}";

        public async Task ApplyAsync() => Assert.IsType<ResourceConnectionPolicySucceeded>(
            (await Target.ApplyAsync(Connection, Snapshot)).Value);

        public void Purge()
        {
            Tombstone = new ResourceConnectionCleanupTombstone(
                Connection.Id,
                Connection.TenantId,
                Connection.Generation + 1,
                ImmutableList.Create(Snapshot),
                DateTime.UtcNow);
            ConnectionInStore = null;
        }

        public void Dispose()
        {
            services.Dispose();
            client.Dispose();
        }
    }
}
