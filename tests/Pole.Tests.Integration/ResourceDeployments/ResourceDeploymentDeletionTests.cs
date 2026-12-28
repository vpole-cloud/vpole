// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using k8s;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Application.Kubernetes;
using Pole.Features.ResourceDeployments.Application.Placements;
using Pole.Features.ResourceDeployments.Application.Reconciliation;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Testing.Kubernetes;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

/// <summary>The network policies of a deployment across its apply and deletion, with the stored fences.</summary>
[Collection(IntegrationTestCollection.Global)]
public sealed class ResourceDeploymentDeletionTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private const string TenantId = "507f1f77bcf86cd799439061";
    private const string GroupId = "507f1f77bcf86cd799439063";
    private const string ScopeId = "507f1f77bcf86cd799439064";
    private const string CellId = "507f1f77bcf86cd799439065";
    private const string TargetId = "507f1f77bcf86cd799439066";
    private const string DeploymentId = "507f1f77bcf86cd799439068";
    private const string Namespace = "pole-deletion-test";
    private const string PolicyName = $"pole-egress-{DeploymentId}";
    private const string MetricsPolicyName = $"pole-telemetry-metrics-{DeploymentId}";

    private static readonly DeploymentTargetNetworkSourceDto Collector = new DeploymentTargetPodNetworkSourceDto(
        "telemetry",
        ImmutableDictionary<string, string>.Empty.Add("app.kubernetes.io/component", "agent"));

    private static readonly ResourceTypeId Type = ResourceTypeId.Create("pole/test-resource");

    private readonly FakeKubernetesApi _api = new FakeKubernetesApi().AddNamespace(Namespace);
    private readonly RecordingAdapter _adapter = new();
    private readonly Clock _clock = new() { Now = new DateTimeOffset(2026, 9, 27, 10, 0, 0, TimeSpan.Zero) };
    private readonly ResourceDeploymentMetrics _metrics = new();
    private readonly ResourceDeploymentSettings _settings = new();
    private EnsureRuntimeCellIngressBaselineOutcome _baseline = new RuntimeCellIngressBaselineReady();
    private DeploymentTargetNetworkSourceDto? _collector = Collector;
    private long _targetRevision = 1;
    private k8s.Kubernetes _kubernetes = null!;
    private ServiceProvider _services = null!;
    private IServiceScope _scope = null!;

    private DateTime Now => _clock.Now.UtcDateTime;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _services = TestServiceProviderFactory.Create(Fixture);
        _scope = _services.CreateScope();
        _kubernetes = _api.CreateClient();
        await Fixture.DbContext.RuntimeCells.InsertOneAsync(
            RuntimeCellFactory.Create(
                    TenantId,
                    GroupId,
                    ScopeId,
                    TargetId,
                    Namespace,
                    new RuntimeCellFactory.CreateOptions(CellId, Now))
                .MarkReady(expectedGeneration: 1, Now));
        await Fixture.DbContext.ResourceDeployments.InsertOneAsync(
            ResourceDeploymentFactory.Create(
                TenantId,
                Type,
                "507f1f77bcf86cd799439062",
                GroupId,
                ScopeId,
                ResolvedResourcePlacement.Create(
                    CellId,
                    TargetId,
                    Namespace,
                    runtimeCellGeneration: 1,
                    targetWorkloadConfigurationRevision: 1,
                    ingress: null,
                    storage: null,
                    ResourceDeploymentTestData.Compute(),
                    Now),
                ResourcePlacementCapability.SingleTarget,
                runtimeCellReady: true,
                ResourceDeploymentFactory.DefaultOptions with { Id = DeploymentId, CreatedAtUtc = Now }));
    }

    public override Task DisposeAsync()
    {
        _kubernetes.Dispose();
        _metrics.Dispose();
        _scope.Dispose();
        _services.Dispose();
        return base.DisposeAsync();
    }

    [Fact]
    public async Task Deletion_RemovesThePolicyBeforeItIsReportedAsFinished()
    {
        await ReconcileAsync();
        Assert.NotEmpty(Policy()!.Spec.Egress);
        Assert.NotEmpty(MetricsPolicy()!.Spec.Ingress);
        await RequestDeletionAsync();
        _api.Fail(request => request.Is("delete", "networkpolicies"), HttpStatusCode.InternalServerError);

        await ReconcileAsync();

        var failed = Assert.IsType<FailedResourceDeploymentState>((await LoadAsync()).State);
        Assert.True(failed.Retryable);
        Assert.Empty(Policy()!.Spec.Egress ?? []);

        await RecoverAsync();
        await ReconcileAsync();

        Assert.IsType<DeletedResourceDeploymentState>((await LoadAsync()).State);
        Assert.Null(Policy());
        Assert.Null(MetricsPolicy());
    }

    [Fact]
    public async Task CollectorAddedToTheTarget_ReachesARunningDeploymentWithItsNextCheck()
    {
        _collector = null;
        await ReconcileAsync();
        Assert.IsType<AppliedResourceDeploymentState>((await LoadAsync()).State);
        Assert.Null(MetricsPolicy());

        _collector = Collector;
        _targetRevision = 2;
        await RecoverAsync();
        await ReconcileAsync();

        Assert.Equal("9187", Assert.Single(Assert.Single(MetricsPolicy()!.Spec.Ingress).Ports).Port.Value);
    }

    [Fact]
    public async Task Workload_IsNotAppliedWhenItsMetricsPolicyBelongsToSomebodyElse()
    {
        await _kubernetes.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
            new V1NetworkPolicy
            {
                Metadata = new V1ObjectMeta { Name = MetricsPolicyName },
                Spec = new V1NetworkPolicySpec { PodSelector = new V1LabelSelector(), PolicyTypes = ["Ingress"] },
            },
            Namespace);

        await ReconcileAsync();

        var failed = Assert.IsType<FailedResourceDeploymentState>((await LoadAsync()).State);
        Assert.Equal("MetricsPolicyReconciliationFailed", failed.FailureCode);
        Assert.False(failed.Retryable);
        Assert.Equal(0, _adapter.Applied);
    }

    /// <summary>A server loses its claim while its write is on its way, and another one finishes the deletion.</summary>
    [Theory]
    [InlineData("create", PolicyName)]
    [InlineData("update", PolicyName)]
    [InlineData("replace-existing", PolicyName)]
    [InlineData("create", MetricsPolicyName)]
    [InlineData("update", MetricsPolicyName)]
    [InlineData("replace-existing", MetricsPolicyName)]
    public async Task WriteThatArrivesAfterTheWholeDeletion_NeitherOpensNorLeavesAPolicy(string write, string policy)
    {
        if (write == "replace-existing")
        {
            await ReconcileAsync();
            _targetRevision = 2;
            await RecoverAsync();
        }

        var applied = _adapter.Applied;
        var gate = _api.Gate(request =>
            request.Is(write == "create" ? "create" : "update", "networkpolicies") &&
            (string?)request.Json!["metadata"]!["name"] == policy);
        var late = ReconcileAsync();
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(20));
        await RequestDeletionAsync();
        await RecoverAsync();
        await ReconcileAsync();
        Assert.IsType<DeletedResourceDeploymentState>((await LoadAsync()).State);
        Assert.Null(Policy());
        Assert.Null(MetricsPolicy());

        gate.Release();
        await late;

        Assert.Null(Policy());
        Assert.Null(MetricsPolicy());
        Assert.Equal(applied, _adapter.Applied);
        Assert.IsType<DeletedResourceDeploymentState>((await LoadAsync()).State);
    }

    [Fact]
    public async Task Workload_IsAppliedOnlyAfterBothPolicyWritesSucceeded()
    {
        _api.Fail(request => request.Is("update", "networkpolicies"), HttpStatusCode.InternalServerError);

        await ReconcileAsync();

        Assert.True(Assert.IsType<FailedResourceDeploymentState>((await LoadAsync()).State).Retryable);
        Assert.Equal(0, _adapter.Applied);
        Assert.Empty(Policy()!.Spec.Egress ?? []);

        await RecoverAsync();
        await ReconcileAsync();

        Assert.IsType<AppliedResourceDeploymentState>((await LoadAsync()).State);
        Assert.Equal(1, _adapter.Applied);
        Assert.NotEmpty(Policy()!.Spec.Egress);
    }

    [Fact]
    public async Task Deletion_IsRetriedUntilTheCellFails_AndThenFinishesWithAClosedPolicy()
    {
        await ReconcileAsync();
        await RequestDeletionAsync();
        _baseline = new RuntimeCellIngressBaselineNamespaceUnavailable(CellId);
        for (var attempt = 1; attempt <= 8; attempt++)
        {
            await ReconcileAsync();
            var failed = Assert.IsType<FailedResourceDeploymentState>((await LoadAsync()).State);
            Assert.Equal("NetworkPolicyRemovalPending", failed.FailureCode);
            Assert.True(failed.Retryable);
            Assert.Equal(attempt, failed.AttemptCount);
            await RecoverAsync();
        }

        var cells = Fixture.DbContext.RuntimeCells;
        var cell = await cells.Find(item => item.Id == CellId).SingleAsync();
        await cells.ReplaceOneAsync(
            item => item.Id == CellId,
            cell.RequestVerification(Now)
                .FailVerification(1, "NamespaceOperationFailed", "Refused.", conclusive: true, Now, Now.AddMinutes(1)));
        _baseline = new RuntimeCellIngressBaselineNotReady(CellId);
        await ReconcileAsync();

        Assert.IsType<DeletedResourceDeploymentState>((await LoadAsync()).State);
        Assert.Empty(Policy()!.Spec.Egress ?? []);
    }

    private V1NetworkPolicy? Policy() => _api.Get<V1NetworkPolicy>(Namespace, PolicyName);

    private V1NetworkPolicy? MetricsPolicy() => _api.Get<V1NetworkPolicy>(Namespace, MetricsPolicyName);

    private Task<ResourceDeployment> LoadAsync() =>
        Fixture.DbContext.ResourceDeployments.Find(item => item.Id == DeploymentId).SingleAsync();

    private async Task RequestDeletionAsync()
    {
        var current = await LoadAsync();
        await Fixture.DbContext.ResourceDeployments.ReplaceOneAsync(
            item => item.Id == DeploymentId,
            current.RequestDeletion(Now));
    }

    /// <summary>Lets the recovery job take over an expired claim, a due retry or a due check.</summary>
    private Task RecoverAsync()
    {
        _clock.Now += TimeSpan.FromMinutes(16);
        return _scope.ServiceProvider.GetRequiredService<RecoverResourceDeployment>()(DeploymentId, Now);
    }

    private async Task ReconcileAsync()
    {
        var current = await LoadAsync();
        await Reconciler()
            .HandleAsync(TenantId, DeploymentId, CellId, current.DesiredGeneration, current.DesiredOperation);
    }

    private ResourceDeploymentReconciler Reconciler()
    {
        var provider = new FixedKubernetesClientProvider(_kubernetes);
        var completion = new ResourceDeploymentCompletionPersistence(
            Fixture.DbContext.ResourceDeployments,
            (operation, ct) => Fixture.DbContext.RunOutcomeInTransactionAsync(operation, cancellationToken: ct),
            (
                session, writes,
                ct) => Fixture.StoreOutboxWrites(session, writes, ct));
        EnsureRuntimeCellIngressBaseline baseline = (_, _) => Task.FromResult(_baseline);
        LoadPolicyDeployment loadDeployment
            = new MongoLoadPolicyDeployment(Fixture.DbContext.ResourceDeployments).InvokeAsync;
        LookupDeploymentTarget lookupTarget = (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(Target(id));
        return new ResourceDeploymentReconciler(
            new ClaimResourceDeploymentOperation(
                Fixture.DbContext.ResourceDeployments,
                _settings,
                _clock,
                new MongoRunTransaction(Fixture.Client),
                Fixture.StoreOutboxWrites).InvokeAsync,
            new PersistResourceDeploymentSuccessOperation(completion, _clock).InvokeAsync,
            new PersistResourceDeploymentFailureOperation(
                completion,
                new ResourceDeploymentRetryDelayPolicy(_settings),
                _clock).InvokeAsync,
            _scope.ServiceProvider.GetRequiredService<LoadResourcePlacement>(),
            _ => (_adapter, ResourcePlacementCapability.SingleTarget),
            lookupTarget,
            baseline,
            new KubernetesResourceEgressPolicyManager(
                new KubernetesResourcePolicyWriter(loadDeployment, lookupTarget, baseline, provider),
                provider,
                _clock).InvokeAsync,
            new KubernetesResourceIngressPolicyManager(
                loadDeployment,
                lookupTarget,
                baseline,
                provider,
                new ResourceIngressPolicyCatalog([])).InvokeMetricsAsync,
            new KubernetesResourcePolicyRemover(baseline, provider).InvokeAsync,
            _metrics,
            NullLogger<ResourceDeploymentReconciler>.Instance);
    }

    private DeploymentTargetLookupDto Target(string id)
    {
        var target = DeploymentTargetNetworkPolicyTests.Target().ToLookupDto();
        return target with
        {
            Id = id,
            Enabled = true,
            WorkloadConfiguration = target.WorkloadConfiguration with
            {
                Revision = _targetRevision,
                NetworkSources = new DeploymentTargetNetworkSourcesDto(
                    _collector is null
                        ? ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty
                        : ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty.Add(
                            "telemetry/collector",
                            _collector)),
            },
            NetworkPolicy = new DeploymentTargetNetworkPolicyDto(
                NetworkPolicyEnforcementStatus.Supported,
                NetworkPolicyReadiness.EnforcementAttested,
                NetworkPolicyReason.OperatorAttestedSupported,
                DateTime.UnixEpoch,
                NetworkPolicyEvidenceSource.OperatorAttestation,
                OverrideEnabled: false,
                EnforcedFromPodStart: false),
        };
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingAdapter : IResourceDeploymentAdapter
    {
        public int Applied { get; private set; }

        public Task<ResourceEgressRules> ResolveEgressAsync(
            ResourceDeploymentReconciliationContext context,
            CancellationToken cancellationToken = default) => Task.FromResult(
            ResourceEgressRules.None with { PeerTcpPorts = [NetworkPort.Create(5432)] });

        public Task<ImmutableList<NetworkPort>> ResolveMetricsPortsAsync(
            ResourceDeploymentReconciliationContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ImmutableList<NetworkPort>>([NetworkPort.Create(9187)]);

        public Task<ResourceDeploymentAdapterResult> ApplyAsync(
            ResourceDeploymentReconciliationContext context,
            CancellationToken cancellationToken = default)
        {
            Applied++;
            return Task.FromResult<ResourceDeploymentAdapterResult>(ResourceDeploymentAdapterResult.Succeeded.Create());
        }

        public Task<ResourceDeploymentAdapterResult> DeleteAsync(
            ResourceDeploymentReconciliationContext context,
            CancellationToken cancellationToken = default) => Task.FromResult<ResourceDeploymentAdapterResult>(
            ResourceDeploymentAdapterResult.Succeeded.Create());
    }
}
