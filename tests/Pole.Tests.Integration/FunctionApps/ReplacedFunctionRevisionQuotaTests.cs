// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using Pole.Features.Functions.Application.Commands;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Runtime.Scaling;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Activation;
using Pole.Features.Functions.Runtime.Agent;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Gateway;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Provisioning;
using Pole.Features.Functions.Runtime.Scaling;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Functions.Protocol;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;
using static Pole.Tests.Integration.FunctionApps.FunctionDeploymentStates;

namespace Pole.Tests.Integration.FunctionApps;

/// <summary>Only the cluster, the Agent and the leases are fakes. The store, quota, provisioner and scaler are real.</summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class ReplacedFunctionRevisionQuotaTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.ActAs(Data.User);
    }

    // The updates follow each other within the drain limit, so all old revisions run beside the serving one at first.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replaced_revisions_leave_only_the_counted_pods_after_the_drain_limit(bool answersStatus)
    {
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    Data.TenantId,
                    QuotaDelta.Create([new QuotaValue(WorkloadInstancesQuota.QuotaKey, 1)]),
                    DateTime.UtcNow));
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(
                new CreateFunctionApp(
                    Data.TenantId,
                    "drain",
                    $"drain-{Data.TenantId}",
                    group.Name,
                    Revision("v0"),
                    [])))
            .RequireCreated();
        var time = new ShiftedTime();
        var cluster = new Cluster(answersStatus);
        using var scaler = new FunctionScaler(
            new MongoFunctionScaleTargetSource(
                Services.GetRequiredService<LoadFunctionScaleSubjects>(),
                Services.GetRequiredService<IServiceScopeFactory>()),
            cluster,
            cluster,
            new Coordinator(time),
            new FunctionResourcePlacementResolver(
                Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>()),
            cluster,
            new FunctionScalerOptions(),
            new FunctionGatewayOptions(),
            time,
            NullLogger<FunctionScaler>.Instance);

        await StartAsync(created.RevisionId);
        for (var update = 1; update <= 3; update++)
        {
            var updated = (await Mediator.Send(Data.Change("drain", Revision($"v{update}")))).RequireSuccess();
            await StartAsync(updated.RevisionId!);
        }

        Assert.Equal(4, cluster.Pods);
        await scaler.RunOnceAsync(CancellationToken.None);
        if (!answersStatus)
            Assert.Equal(4, cluster.Pods);

        time.Shift = TimeSpan.FromMinutes(5);
        for (var pass = 0; pass < 3; pass++)
            await scaler.RunOnceAsync(CancellationToken.None);

        var revisions = await DbContext.FunctionRevisions
            .Find(item => item.FunctionAppId == created.FunctionAppId)
            .SortBy(item => item.RevisionNumber)
            .ToListAsync();
        Assert.All(revisions.SkipLast(1), item => Assert.IsType<RetiredFunctionRevisionStatus>(item.Status));
        Assert.IsType<ActiveFunctionRevisionStatus>(revisions[^1].Status);
        Assert.Equal(1, cluster.Pods);
        Assert.Equal(3, cluster.ScaledServices.Count);
        Assert.DoesNotContain(cluster.ScaledServices, service => service == cluster.LastStartedService);
        var usage = await Fixture.Database
            .GetCollection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(item => item.TenantId == Data.TenantId)
            .SingleAsync();
        Assert.Equal(1, QuotaValues.GetValue(usage.Values, WorkloadInstancesQuota.QuotaKey));

        async Task StartAsync(string revisionId)
        {
            var deployment = await DbContext.ResourceDeployments
                .Find(item => item.Id == created.Placement.DeploymentId)
                .SingleAsync();
            await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deployment.Id, Applied(deployment));
            var app = await DbContext.FunctionApps.Find(item => item.Id == created.FunctionAppId).SingleAsync();
            var revision = await DbContext.FunctionRevisions.Find(item => item.Id == revisionId).SingleAsync();
            var outcome = await new FunctionRevisionProvisioner(
                cluster,
                cluster,
                Services.GetRequiredService<MarkFunctionRevisionReady>(),
                Services.GetRequiredService<PromoteFunctionRevision>(),
                NullLogger<FunctionRevisionProvisioner>.Instance).ProvisionAsync(
                new FunctionRevisionInKubernetes(
                    app,
                    revision,
                    new FunctionResourcePlacement(
                        app.Placement.ResourceDeploymentId,
                        app.Placement.RuntimeCellId,
                        app.Placement.DeploymentTargetId,
                        "ns",
                        "507f1f77bcf86cd799439044",
                        ResourceDeploymentTestData.ContractCompute(app.Placement.DeploymentTargetId))),
                CancellationToken.None);
            Assert.IsType<FunctionRevisionProvisioningCompleted>(outcome.Value);
        }
    }

    private sealed class ShiftedTime : TimeProvider
    {
        public TimeSpan Shift { get; set; }

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Shift;
    }

    private static FunctionAppSpec Revision(string tag) => new(
        new FunctionImageRequest("registry.example", "team/functions", tag),
        new FunctionAppConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretKey>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(1, 1, 4, 8, 0, 30),
        [
            new FunctionHandlerRequest(
                "webhook",
                4,
                new HttpFunctionTriggerRequest("orders", ["POST"], FunctionExposure.Internal)),
        ]);

    /// <summary>One pod for each started revision.</summary>
    private sealed class Cluster(
        bool answersStatus
    ) : IFunctionRevisionActivator, IFunctionAgentClient, IFunctionEndpointRegistry, IFunctionRevisionKubernetesManager
    {
        private readonly ConcurrentDictionary<string, FunctionReplicaState> _byService = new();

        public ConcurrentQueue<string> ScaledServices { get; } = [];

        public string? LastStartedService { get; private set; }

        public int Pods => _byService.Values.Sum(state => state.Desired);

        public Task<FunctionRevisionActivationOutcome> EnsureActiveAsync(
            FunctionRevisionInKubernetes subject,
            CancellationToken cancellationToken = default,
            bool forceScaleFence = false)
        {
            _byService[subject.ServiceName] = new FunctionReplicaState(1, 1, 1, 1);
            LastStartedService = subject.ServiceName;
            return Task.FromResult<FunctionRevisionActivationOutcome>(
                GetSnapshot(
                    new FunctionServiceKey(
                        subject.Placement.DeploymentTargetId,
                        subject.Namespace,
                        subject.ServiceName)));
        }

        public FunctionEndpointSnapshot GetSnapshot(FunctionServiceKey service) => new(
            service,
            _byService.GetValueOrDefault(service.ServiceName)?.Desired > 0
                ? [new FunctionEndpoint("10.0.0.1", 8080, $"pod-{service.ServiceName}")]
                : [],
            DateTimeOffset.UtcNow);

        public void ReplaceTarget(string deploymentTargetId, IEnumerable<V1EndpointSlice> slices) =>
            throw new NotSupportedException();

        public void ApplySlice(string deploymentTargetId, V1EndpointSlice slice) => throw new NotSupportedException();

        public void DeleteSlice(
            string deploymentTargetId,
            string @namespace,
            string sliceName) => throw new NotSupportedException();

        public void RemoveTarget(string deploymentTargetId) => throw new NotSupportedException();

        public Task<FunctionRevisionKubernetesMutationOutcome> ApplyAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<string?> ReadStartProblemAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task<FunctionRevisionKubernetesMutationOutcome> UpdateNetworkPolicyWaitAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionRevisionKubernetesMutationOutcome> DeleteAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionRevisionKubernetesMutationOutcome> ScaleProvisioningAsync(
            FunctionRevisionInKubernetes revision,
            int replicas,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionRevisionKubernetesMutationOutcome> ScaleAsync(
            FunctionRevisionInKubernetes revision,
            int replicas,
            long coordinationGeneration,
            CancellationToken cancellationToken = default)
        {
            ScaledServices.Enqueue(revision.ServiceName);
            _byService[revision.ServiceName] = new FunctionReplicaState(
                replicas,
                replicas,
                replicas,
                replicas,
                true,
                coordinationGeneration);
            return Task.FromResult<FunctionRevisionKubernetesMutationOutcome>(
                new FunctionRevisionKubernetesMutationCompleted());
        }

        public Task<FunctionReplicaStateOutcome> ReadReplicaStateAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<FunctionReplicaStateOutcome>(_byService[revision.ServiceName]);

        public Task<FunctionAgentProtocolResponse<FunctionAgentMetadataResponse>> GetMetadataAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            CancellationToken cancellationToken) => Task.FromResult(
            new FunctionAgentProtocolResponse<FunctionAgentMetadataResponse>(
                HttpStatusCode.OK,
                new FunctionAgentMetadataResponse(
                    PoleFunctionProtocol.Version,
                    "test-runtime",
                    endpoint.TargetUid!,
                    app.Id,
                    revision.Id,
                    FunctionAgentLifecycleState.Accepting,
                    [new FunctionHandlerMetadata("webhook", FunctionTriggerKind.Http, 4)]),
                Error: null));

        public async Task<FunctionAgentProtocolResponse<FunctionAgentStatusResponse>> GetStatusAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            CancellationToken cancellationToken)
        {
            if (!answersStatus)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new FunctionAgentProtocolResponse<FunctionAgentStatusResponse>(
                HttpStatusCode.OK,
                new FunctionAgentStatusResponse(
                    PoleFunctionProtocol.Version,
                    endpoint.TargetUid!,
                    FunctionAgentLifecycleState.Accepting,
                    new FunctionCapacityStatus(8, 0, 0, 8),
                    [new FunctionHandlerCapacityStatus("webhook", new FunctionCapacityStatus(4, 0, 0, 4))],
                    [],
                    false,
                    DateTimeOffset.UtcNow),
                Error: null);
        }

        public Task<FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>> ReserveAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            ReserveFunctionAttemptRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FunctionAgentProtocolResponse<StartFunctionAttemptResponse>> ExecuteAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            string attemptId,
            ExecuteFunctionAttemptRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>> ObserveAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            string attemptId,
            int waitUpToMilliseconds,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>One owner without competition: every lease is granted.</summary>
    private sealed class Coordinator(
        TimeProvider time
    ) : IFunctionScalingCoordinator
    {
        private readonly Dictionary<FunctionRevisionCoordinationKey, FunctionQuiescingIntent> _quiescing = [];
        private readonly Dictionary<FunctionRevisionCoordinationKey, int> _desired = [];
        private long _generation;

        public Task<FunctionScalerOwnershipDecision> TryAcquireOwnershipAsync(
            FunctionRevisionCoordinationKey key,
            FunctionScalerOwnershipRequest request,
            CancellationToken cancellationToken = default) => Grant(request.OperationId, request.OwnerId);

        public Task<FunctionScalerOwnershipDecision> RenewOwnershipAsync(
            FunctionRevisionCoordinationKey key,
            FunctionScalerOwnershipToken token,
            CancellationToken cancellationToken = default) => Grant(token.OperationId, token.OwnerId);

        public Task<FunctionScalerOwnershipReleaseDecision> ReleaseOwnershipAsync(
            FunctionRevisionCoordinationKey key,
            FunctionScalerOwnershipToken token,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(FunctionScalerOwnershipReleaseDecision.Released);

        public Task<FunctionQuiescingDecision> BeginQuiescingAsync(
            FunctionRevisionCoordinationKey key,
            FunctionQuiescingBeginRequest request,
            CancellationToken cancellationToken = default)
        {
            var now = time.GetUtcNow();
            var intent = new FunctionQuiescingIntent(
                request.OperationId,
                "q",
                ++_generation,
                now,
                now.AddMinutes(5),
                request.IsServing);
            _quiescing[key] = intent;
            return Task.FromResult(
                new FunctionQuiescingDecision(
                    FunctionQuiescingDecisionKind.Granted,
                    new FunctionQuiescingLease(intent.OperationId, intent.LeaseId, intent.Epoch, intent.ExpiresAtUtc),
                    0));
        }

        public Task<FunctionQuiescingCompleteDecision> CompleteQuiescingAsync(
            FunctionRevisionCoordinationKey key,
            FunctionQuiescingCompleteRequest request,
            CancellationToken cancellationToken = default)
        {
            _quiescing.Remove(key);
            return Task.FromResult(FunctionQuiescingCompleteDecision.Completed);
        }

        public Task<FunctionScaleBeginDecision> BeginScaleAsync(
            FunctionRevisionCoordinationKey key,
            FunctionScaleBeginRequest request,
            CancellationToken cancellationToken = default)
        {
            _desired[key] = request.DesiredReplicas;
            return Task.FromResult(
                new FunctionScaleBeginDecision(
                    FunctionScaleBeginDecisionKind.Granted,
                    new FunctionScaleLease(
                        request.OperationId,
                        "s",
                        ++_generation,
                        request.DesiredReplicas,
                        time.GetUtcNow().AddMinutes(5)),
                    0));
        }

        public Task<FunctionScaleCompleteDecision> CompleteScaleAsync(
            FunctionRevisionCoordinationKey key,
            FunctionScaleCompleteRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(FunctionScaleCompleteDecision.Completed);

        public Task<FunctionRevisionCoordinatorSnapshot> GetSnapshotAsync(
            FunctionRevisionCoordinationKey key,
            CancellationToken cancellationToken = default) => Task.FromResult(
            new FunctionRevisionCoordinatorSnapshot(
                key,
                "one",
                _generation,
                _desired.TryGetValue(key, out var desired) ? desired : null,
                DateTimeOffset.MinValue,
                new FunctionAdmissionSnapshot(0, 0, new Dictionary<string, int>()),
                null,
                _quiescing.GetValueOrDefault(key),
                null,
                null,
                TimeSpan.MaxValue));

        private Task<FunctionScalerOwnershipDecision> Grant(string operationId, string ownerId) => Task.FromResult(
            new FunctionScalerOwnershipDecision(
                FunctionScalerOwnershipDecisionKind.Granted,
                new FunctionScalerOwnershipToken(operationId, ownerId, "lease", "one", time.GetUtcNow().AddSeconds(10)),
                0));
    }
}
