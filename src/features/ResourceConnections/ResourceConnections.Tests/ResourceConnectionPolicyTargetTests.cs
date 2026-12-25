// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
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

    [Fact]
    public async Task ChangedPort_WhenEveryPolicyCanBeWritten_ReplacesThemWithoutADeletion()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        var written = fixture.Writes.Count;

        var result = await fixture.ApplyNextAsync(fixture.Snapshot with { DestinationPort = 9090 });

        Assert.IsType<ResourceConnectionPolicySucceeded>(result.Value);
        Assert.Equal(
            [
                ("update", "other-source-namespace"), ("update", "source-namespace"),
                ("update", "destination-namespace"),
            ],
            fixture.Writes.Skip(written).Select(request => (request.Verb, request.Namespace)));
        Assert.All(fixture.Api.List<V1NetworkPolicy>(), policy => Assert.Equal("9090", Port(policy).Port.Value));
    }

    [Fact]
    public async Task ChangedPort_WhenNoEgressCanBeWritten_ClosesTheOldPortUntilARetrySucceeds()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.Refuse("update", "source-namespace");
        fixture.Refuse("update", "other-source-namespace");
        var moved = fixture.Snapshot with { DestinationPort = 9090 };

        Assert.IsType<ResourceConnectionPolicyRequestRejected>((await fixture.ApplyNextAsync(moved)).Value);

        Assert.Empty(fixture.PolicyKeys);
        Assert.All(fixture.Writes.Where(request => request.Verb == "delete"), AssertFenced);
        Assert.IsType<ResourceConnectionPolicySucceeded>(
            (await fixture.Target.ApplyAsync(fixture.ConnectionInStore!, moved)).Value);
        Assert.Equal(3, fixture.PolicyKeys.Count());
        Assert.All(fixture.Api.List<V1NetworkPolicy>(), policy => Assert.Equal("9090", Port(policy).Port.Value));
    }

    [Fact]
    public async Task ChangedPort_WhenOneEgressFails_OpensTheNewPortOnlyForTheOtherSource()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.Refuse("update", "source-namespace");

        var result = await fixture.ApplyNextAsync(fixture.Snapshot with { DestinationPort = 9090 });

        Assert.IsType<ResourceConnectionPolicyRequestRejected>(result.Value);
        Assert.Equal(["other-source-deployment"], fixture.IngressSources);
        Assert.Equal([fixture.IngressKey, OtherEgress(fixture)], fixture.PolicyKeys);
        Assert.All(fixture.Api.List<V1NetworkPolicy>(), policy => Assert.Equal("9090", Port(policy).Port.Value));
    }

    [Fact]
    public async Task ChangedPort_WhenTheIngressWriteFails_ClosesTheOldPortAtTheSources()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.Refuse("update", "destination-namespace");

        var result = await fixture.ApplyNextAsync(fixture.Snapshot with { DestinationPort = 9090 });

        Assert.IsType<ResourceConnectionPolicyRequestRejected>(result.Value);
        Assert.All(
            fixture.Api.List<V1NetworkPolicy>().Where(policy => policy.Spec.Egress is not null),
            policy => Assert.Equal("9090", Port(policy).Port.Value));
    }

    [Fact]
    public async Task ChangedPort_WhenTheBaselineIsNotReady_ClosesTheOldPortAndOpensNothing()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.BaselineOutcome = new RuntimeCellIngressBaselineNotReady(fixture.Snapshot.DestinationRuntimeCellId);

        var result = await fixture.ApplyNextAsync(fixture.Snapshot with { DestinationPort = 9090 });

        Assert.IsType<ResourceConnectionPolicyBaselineUnavailable>(result.Value);
        Assert.Empty(fixture.PolicyKeys);
    }

    [Fact]
    public async Task ReplacedDestination_WhenNoEgressCanBeWritten_ClosesTheOldDestinationAtBothEnds()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.Refuse("update", "source-namespace");
        fixture.Refuse("update", "other-source-namespace");

        var result = await fixture.ApplyNextAsync(
            fixture.Snapshot with { DestinationResourceDeploymentId = "new-destination-deployment" });

        Assert.IsType<ResourceConnectionPolicyRequestRejected>(result.Value);
        Assert.Empty(fixture.PolicyKeys);
    }

    [Fact]
    public async Task RemovedSource_WhenTheBaselineIsNotReady_LosesAccessAndTheOtherSourceKeepsIt()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.BaselineOutcome = new RuntimeCellIngressBaselineNotReady(fixture.Snapshot.DestinationRuntimeCellId);

        var result = await fixture.ApplyNextAsync(fixture.WithSources("other-source"));

        Assert.IsType<ResourceConnectionPolicyBaselineUnavailable>(result.Value);
        Assert.Equal(["other-source-deployment"], fixture.IngressSources);
        Assert.Equal([fixture.IngressKey, OtherEgress(fixture)], fixture.PolicyKeys);
    }

    [Fact]
    public async Task ReplacedSource_WhenTheNewEgressFails_LosesAccess()
    {
        using var fixture = new Fixture();
        await fixture.ApplyNextAsync(fixture.WithSources("source"));
        fixture.Refuse("create", "new-source-namespace");

        var result = await fixture.ApplyNextAsync(fixture.WithSources("new-source"));

        Assert.IsType<ResourceConnectionPolicyRequestRejected>(result.Value);
        Assert.Empty(fixture.PolicyKeys);
    }

    [Fact]
    public async Task RemovedSource_WhenAnotherEgressFails_LosesAccessAndTheHealthySourceKeepsIt()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.Refuse("create", "new-source-namespace");

        var result = await fixture.ApplyNextAsync(fixture.WithSources("new-source", "other-source"));

        Assert.IsType<ResourceConnectionPolicyRequestRejected>(result.Value);
        Assert.Equal(["other-source-deployment"], fixture.IngressSources);
        Assert.Equal([fixture.IngressKey, OtherEgress(fixture)], fixture.PolicyKeys);
    }

    [Fact]
    public async Task UnchangedSource_WhenItsEgressCannotBeRead_KeepsItsAccess()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        var before = fixture.PolicyKeys.ToArray();
        fixture.Refuse("get", "source-namespace");

        var result = await fixture.Target.ApplyAsync(fixture.Connection, fixture.Snapshot);

        Assert.IsType<ResourceConnectionPolicyRequestRejected>(result.Value);
        Assert.Equal(before, fixture.PolicyKeys);
        Assert.Equal(["other-source-deployment", "source-deployment"], fixture.IngressSources);
    }

    [Fact]
    public async Task NewConnection_WhenNoEgressCanBeWritten_CreatesNoIngress()
    {
        using var fixture = new Fixture();
        fixture.Refuse("create", "source-namespace");
        fixture.Refuse("create", "other-source-namespace");

        var result = await fixture.Target.ApplyAsync(fixture.Connection, fixture.Snapshot);

        Assert.IsType<ResourceConnectionPolicyRequestRejected>(result.Value);
        Assert.Empty(fixture.PolicyKeys);
    }

    [Fact]
    public async Task SnapshotWithoutSources_NeverWritesAnIngressForEverySource()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        var empty = fixture.Snapshot with { Sources = [] };
        var active = (ActiveResourceConnection)fixture.Connection.Lifecycle;
        // The factory refuses this, but a stored record is loaded without it.
        fixture.ConnectionInStore = fixture.Connection with
        {
            Lifecycle = active with { Targets = [active.Targets[0] with { Snapshot = empty }] },
        };

        await fixture.Target.ApplyAsync(fixture.ConnectionInStore, empty);

        Assert.Empty(fixture.PolicyKeys);
    }

    [Fact]
    public async Task SeveralFailures_ReportTheFirstOne()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.Refuse("create", "new-source-namespace", HttpStatusCode.NotFound);
        fixture.Refuse("update", "destination-namespace", HttpStatusCode.Conflict);
        fixture.Refuse("delete", "source-namespace");

        var result = await fixture.ApplyNextAsync(fixture.WithSources("new-source", "other-source"));

        Assert.IsType<ResourceConnectionPolicyNamespaceUnavailable>(result.Value);
    }

    [Fact]
    public async Task TransportError_PostponesTheRevocationAndKeepsTheFirstFailure()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.Refuse("create", "new-source-namespace", HttpStatusCode.NotFound);
        fixture.Api.Disconnect(request => request.Namespace == "destination-namespace", times: 1);
        var next = fixture.WithSources("new-source", "other-source");

        var result = await fixture.ApplyNextAsync(next);

        Assert.IsType<ResourceConnectionPolicyNamespaceUnavailable>(result.Value);
        Assert.DoesNotContain(fixture.Writes, request => request.Verb == "delete");
        await fixture.Target.ApplyAsync(fixture.ConnectionInStore!, next);
        Assert.DoesNotContain(fixture.EgressKey("source-namespace", "source-deployment"), fixture.PolicyKeys);
    }

    [Fact]
    public async Task FailedDeletionOfOneOldEgress_DoesNotKeepTheOthers()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.Refuse("delete", "other-source-namespace");

        var result = await fixture.ApplyNextAsync(fixture.WithSources("new-source"));

        Assert.IsType<ResourceConnectionPolicyRequestRejected>(result.Value);
        Assert.Equal(["new-source-deployment"], fixture.IngressSources);
        Assert.Equal(
            [
                fixture.IngressKey, fixture.EgressKey("new-source-namespace", "new-source-deployment"),
                OtherEgress(fixture),
            ],
            fixture.PolicyKeys);
    }

    [Theory]
    [InlineData("get", "destination-namespace")]
    [InlineData("delete", "other-source-namespace")]
    public async Task DesiredStateChangedBetweenTwoSteps_StopsTheRemainingRevocation(string verb, string step)
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.Refuse("create", "new-source-namespace");
        var gate = fixture.Api.Gate(request => request.Is(verb, "networkpolicies") && request.Namespace == step);
        var delayed = fixture.ApplyNextAsync(fixture.WithSources("new-source"));
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));

        fixture.ConnectionInStore = fixture.ConnectionInStore!.RefreshResolvedTargets([fixture.Snapshot]);
        gate.Release();

        Assert.IsType<ResourceConnectionPolicyDesiredStateChanged>((await delayed).Value);
        Assert.Contains(fixture.EgressKey("source-namespace", "source-deployment"), fixture.PolicyKeys);
        // The ingress is already deleted when the first egress deletion runs, but not when it is only read.
        Assert.Equal(verb == "get", fixture.PolicyKeys.Contains(fixture.IngressKey));
    }

    [Theory]
    [InlineData("get")]
    [InlineData("delete")]
    public async Task DeletedConnection_WhenTheIngressCannotBeRemoved_StillLosesItsEgress(string verb)
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.Purge();
        fixture.Refuse(verb, "destination-namespace");

        var result = await fixture.Target.DeleteTombstoneAsync(fixture.Tombstone!, fixture.Snapshot);

        Assert.IsType<ResourceConnectionPolicyRequestRejected>(result.Value);
        Assert.Equal([fixture.IngressKey], fixture.PolicyKeys);
    }

    [Fact]
    public async Task DeletedConnection_WhenThePoliciesCannotBeListed_IsNotReportedAsClean()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.Purge();
        fixture.Api.Fail(request => request.Is("list", "networkpolicies"), HttpStatusCode.NotFound);

        var result = await fixture.Target.DeleteTombstoneAsync(fixture.Tombstone!, fixture.Snapshot);

        Assert.IsType<ResourceConnectionPolicyRequestRejected>(result.Value);
        Assert.DoesNotContain(fixture.IngressKey, fixture.PolicyKeys);
    }

    [Fact]
    public async Task DeletedConnection_WhenItsAuthorityChangesBetweenTwoDeletions_StopsTheRest()
    {
        using var fixture = new Fixture();
        await fixture.ApplyAsync();
        fixture.Purge();
        var gate = fixture.Api.Gate(request =>
            request.Is("delete", "networkpolicies") && request.Namespace == "destination-namespace");
        var delayed = fixture.Target.DeleteTombstoneAsync(fixture.Tombstone!, fixture.Snapshot);
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));

        fixture.Tombstone = fixture.Tombstone! with { Generation = fixture.Tombstone!.Generation + 1 };
        gate.Release();

        Assert.IsType<ResourceConnectionPolicyDesiredStateChanged>((await delayed).Value);
        Assert.Equal(2, fixture.PolicyKeys.Count());
    }

    private static string OtherEgress(Fixture fixture) =>
        fixture.EgressKey("other-source-namespace", "other-source-deployment");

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
            .AddNamespace("other-source-namespace")
            .AddNamespace("new-source-namespace");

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

        public string IngressKey => $"destination-namespace/pole-connection-{Connection.Id}";

        public IEnumerable<string> IngressSources =>
            Api.Get<V1NetworkPolicy>("destination-namespace", $"pole-connection-{Connection.Id}")!
                .Spec
                .Ingress
                .Single()
                .FromProperty
                .Select(peer => peer.PodSelector.MatchLabels[ResourceConnectionPolicyManifestBuilder.DeploymentLabel]);

        public string EgressKey(string sourceNamespace, string sourceDeployment) =>
            $"{sourceNamespace}/{ResourceConnectionPolicyManifestBuilder.EgressPolicyName(Connection.Id, sourceDeployment)}";

        public async Task ApplyAsync() => Assert.IsType<ResourceConnectionPolicySucceeded>(
            (await Target.ApplyAsync(Connection, Snapshot)).Value);

        /// <summary>Gives the connection new resolved values and applies them.</summary>
        public Task<ResourceConnectionPolicyApplyOutcome> ApplyNextAsync(ConnectionTargetSnapshot next)
        {
            ConnectionInStore = ConnectionInStore!.RefreshResolvedTargets([next]);
            return Target.ApplyAsync(ConnectionInStore, next);
        }

        public ConnectionTargetSnapshot WithSources(params string[] names) => Snapshot with
        {
            Sources =
            [
                .. names.Select(name =>
                    new ConnectionSourcePlacement($"{name}-deployment", $"{name}-cell", $"{name}-namespace")),
            ],
        };

        /// <summary>Kubernetes refuses the next matching request for a network policy.</summary>
        public void Refuse(string verb, string ns, HttpStatusCode status = HttpStatusCode.Forbidden) =>
            Api.Fail(request => request.Is(verb, "networkpolicies") && request.Namespace == ns, status);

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
