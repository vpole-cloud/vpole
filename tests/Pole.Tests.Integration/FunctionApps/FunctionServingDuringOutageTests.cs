// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Application.Kubernetes;
using Pole.Features.ResourceDeployments.Application.Placements;
using Pole.Features.ResourceDeployments.Application.Reconciliation;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Core.Kubernetes;
using Pole.Testing.Kubernetes;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceGroups;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

/// <summary>
///     A function whose pods run keeps serving when a check of its deployment only got no answer from the cluster.
///     The reconciler, the network policy writers and the check of the runtime cell are the real ones.
/// </summary>
[Collection(IntegrationTestCollection.Global)]
public sealed class FunctionServingDuringOutageTests(
    MongoReplicaSetFixture fixture
) : RuntimeCellLifecycleTestBase(fixture, true), IIsolatedIntegrationTest
{
    private readonly FakeKubernetesApi _api = new();
    private readonly ResourceDeploymentMetrics _metrics = new();

    private readonly ResourceDeploymentSettings _settings = new()
    {
        ClaimLeaseSeconds = 30, InitialRetryDelaySeconds = 1, MaximumRetryDelaySeconds = 10,
    };

    private k8s.Kubernetes _kubernetes = null!;
    private CreateFunctionAppResponse _created = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.ActAs(Data.User);
        _kubernetes = _api.CreateClient();
        await CreateServingAsync();
    }

    public override Task DisposeAsync()
    {
        _kubernetes.Dispose();
        _metrics.Dispose();
        return base.DisposeAsync();
    }

    [Theory]
    [InlineData(Outage.Connection)]
    [InlineData(Outage.Timeout)]
    [InlineData(Outage.ServiceUnavailable)]
    public async Task Function_serves_after_a_check_without_an_answer(Outage outage)
    {
        await RequestCheckAsync();
        Break(outage, IsEgressPolicy);

        await ReconcileAsync();

        await AssertFailedAsync("EgressPolicyReconciliationFailed");
        await AssertServesAsync();
    }

    [Fact]
    public async Task Function_serves_after_its_cell_failed_without_an_answer()
    {
        _api.Disconnect();
        await FailCellAsync();
        await RequestCheckAsync();

        await ReconcileAsync();

        await AssertFailedAsync("RuntimeCellNotReady");
        await AssertServesAsync();
    }

    [Fact]
    public async Task Function_serves_when_a_change_is_saved_after_its_cell_failed_without_an_answer()
    {
        _api.Disconnect();
        await FailCellAsync();

        (await Mediator.Send(Data.Change("outage", RevisionRequest(), ["changed"]))).RequireSuccess();

        Assert.IsType<WaitingForRuntimeCellResourceDeploymentState>((await DeploymentAsync()).State);
        await AssertServesAsync();
    }

    private void Break(Outage outage, Func<FakeKubernetesRequest, bool> match)
    {
        switch (outage)
        {
            case Outage.Connection:
                _api.Disconnect(match);
                break;
            case Outage.Timeout:
                _api.Break(
                    match,
                    () => new TaskCanceledException("Kubernetes stopped answering.", new TimeoutException()));
                break;
            case Outage.ServiceUnavailable:
                _api.Fail(match, HttpStatusCode.ServiceUnavailable, int.MaxValue);
                break;
        }
    }

    private bool IsEgressPolicy(FakeKubernetesRequest request) => request.Resource == "networkpolicies" &&
        $"{request.Name}{request.Body}".Contains(
            $"pole-egress-{_created.Placement.DeploymentId}",
            StringComparison.Ordinal);

    private async Task AssertServesAsync() => Assert.IsType<FunctionResourcePlacement>(
        (await new FunctionResourcePlacementResolver(
            Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>()).ResolveForServingAsync(
            await AppAsync())).Value);

    private async Task AssertFailedAsync(string code)
    {
        var failed = Assert.IsType<FailedResourceDeploymentState>((await DeploymentAsync()).State);
        Assert.Equal(code, failed.FailureCode);
        Assert.True(failed.Retryable);
    }

    /// <summary>Creates a function, applies its deployment through the reconciler and promotes its revision.</summary>
    private async Task CreateServingAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        _created = (await Mediator.Send(
            new CreateFunctionApp(
                Data.TenantId,
                "outage",
                $"outage-{Data.TenantId}",
                group.Name,
                RevisionRequest(),
                []))).RequireCreated();
        await CheckCellAsync();
        await ChangeDeploymentAsync(deployment => deployment.MarkRuntimeCellReady(DateTime.UtcNow));
        await ReconcileAsync();
        Assert.IsType<AppliedResourceDeploymentState>((await DeploymentAsync()).State);
        (await Services.GetRequiredService<MarkFunctionRevisionReady>()(
            Data.TenantId,
            _created.FunctionAppId,
            _created.RevisionId)).RequireLifecycleSuccess();
        (await Services.GetRequiredService<PromoteFunctionRevision>()(
            Data.TenantId,
            _created.FunctionAppId,
            _created.RevisionId)).RequireLifecycleSuccess();
    }

    /// <summary>Runs the checks of the ready cell until it fails.</summary>
    private async Task FailCellAsync()
    {
        var ready = await CellAsync();
        await CreateRecoveryJob(ready.UpdatedAtUtc.AddMinutes(6)).RecoverAsync();
        for (var attempt = 0; attempt < RuntimeCell.VerificationAttempts; attempt++)
            await CheckCellAsync();
        Assert.IsType<FailedRuntimeCellState>((await CellAsync()).State);
    }

    private async Task CheckCellAsync()
    {
        var cell = await CellAsync();
        var due = (cell.State as VerifyingRuntimeCellState)?.NextCheckAtUtc ?? cell.UpdatedAtUtc;
        await CreateReconciliationProgress(due, CellManager().EnsureCreatedAsync).HandleAsync(ReconciliationEvent(cell));
    }

    private Task RequestCheckAsync() =>
        ChangeDeploymentAsync(deployment => deployment.RequestVerification(DateTime.UtcNow));

    private async Task ReconcileAsync()
    {
        var current = await DeploymentAsync();
        await Reconciler()
            .HandleAsync(
                current.TenantId,
                current.Id,
                current.RuntimeCellId,
                current.DesiredGeneration,
                current.DesiredOperation);
    }

    private KubernetesRuntimeCellNamespaceManager CellManager() => new(new FixedKubernetesClientProvider(_kubernetes));

    private ResourceDeploymentReconciler Reconciler()
    {
        var provider = new FixedKubernetesClientProvider(_kubernetes);
        var completion = new ResourceDeploymentCompletionPersistence(
            DbContext.ResourceDeployments,
            (operation, ct) => DbContext.RunOutcomeInTransactionAsync(operation, cancellationToken: ct),
            (
                session, writes,
                ct) => Fixture.StoreOutboxWrites(session, writes, ct));
        EnsureRuntimeCellIngressBaseline baseline = (request, ct) => new KubernetesEnsureRuntimeCellIngressBaseline(
            CreateLifecyclePersistence(DateTime.UtcNow),
            CellManager().EnsureCreatedAsync).InvokeAsync(
            request.TenantId,
            request.RuntimeCellId,
            request.DeploymentTargetId,
            request.KubernetesNamespace,
            ct);
        LoadPolicyDeployment loadDeployment = new MongoLoadPolicyDeployment(DbContext.ResourceDeployments).InvokeAsync;
        LookupDeploymentTarget lookupTarget = (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(Target(id));
        var ingress = new KubernetesResourceIngressPolicyManager(
            loadDeployment,
            lookupTarget,
            baseline,
            provider,
            new ResourceIngressPolicyCatalog([FunctionIngressPolicyDefinition.Gateway]));
        var adapter = new FunctionResourceDeploymentAdapter(
            Services.GetRequiredService<LoadFunctionAppById>(),
            Services.GetRequiredService<LoadFunctionAppRevisions>(),
            Services.GetRequiredService<LoadFunctionAppRevisionReferences>(),
            new FunctionRevisionKubernetesManager(
                provider,
                lookupTarget,
                baseline,
                [],
                Services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new NetworkPolicyWaitOptions())),
            new FunctionFinishedRevisionCleanup(
                Services.GetRequiredService<LoadFunctionAppRevisions>(),
                provider,
                NullLogger<FunctionFinishedRevisionCleanup>.Instance),
            ingress.InvokeAsync,
            (_, _) => Task.FromResult<IReadOnlyList<EffectiveTelemetryDestination>>([]),
            NullLogger<FunctionResourceDeploymentAdapter>.Instance);
        return new ResourceDeploymentReconciler(
            new ClaimResourceDeploymentOperation(
                DbContext.ResourceDeployments,
                _settings,
                TimeProvider.System,
                new MongoRunTransaction(Fixture.Client),
                Fixture.StoreOutboxWrites).InvokeAsync,
            new PersistResourceDeploymentSuccessOperation(completion, TimeProvider.System).InvokeAsync,
            new PersistResourceDeploymentFailureOperation(
                completion,
                new ResourceDeploymentRetryDelayPolicy(_settings),
                TimeProvider.System).InvokeAsync,
            Services.GetRequiredService<LoadResourcePlacement>(),
            _ => (adapter, ResourcePlacementCapability.SingleTarget),
            lookupTarget,
            baseline,
            new KubernetesResourceEgressPolicyManager(
                new KubernetesResourcePolicyWriter(loadDeployment, lookupTarget, baseline, provider),
                provider,
                TimeProvider.System).InvokeAsync,
            ingress.InvokeMetricsAsync,
            new KubernetesResourcePolicyRemover(baseline, provider).InvokeAsync,
            _metrics,
            NullLogger<ResourceDeploymentReconciler>.Instance);
    }

    private static DeploymentTargetLookupDto Target(string id)
    {
        var target = DeploymentTargetNetworkPolicyTests.Target().ToLookupDto();
        return target with
        {
            Id = id,
            Enabled = true,
            NetworkPolicy = new DeploymentTargetNetworkPolicyDto(
                NetworkPolicyEnforcementStatus.Supported,
                NetworkPolicyReadiness.EnforcementAttested,
                NetworkPolicyReason.OperatorAttestedSupported,
                DateTime.UnixEpoch,
                NetworkPolicyEvidenceSource.OperatorAttestation,
                OverrideEnabled: false,
                EnforcedFromPodStart: false),
            WorkloadConfiguration = target.WorkloadConfiguration with
            {
                NetworkSources = new DeploymentTargetNetworkSourcesDto(
                    ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty.Add(
                        FunctionResourceDeployment.GatewaySourceName,
                        new DeploymentTargetCidrNetworkSourceDto("192.0.2.9/32"))),
            },
        };
    }

    private async Task ChangeDeploymentAsync(Func<ResourceDeployment, ResourceDeployment> change)
    {
        var current = await DeploymentAsync();
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == current.Id, change(current));
    }

    private Task<ResourceDeployment> DeploymentAsync() =>
        DbContext.ResourceDeployments.Find(item => item.Id == _created.Placement.DeploymentId).SingleAsync();

    private Task<RuntimeCell> CellAsync() =>
        DbContext.RuntimeCells.Find(item => item.Id == _created.Placement.RuntimeCellId).SingleAsync();

    private Task<FunctionApp> AppAsync() =>
        DbContext.FunctionApps.Find(item => item.Id == _created.FunctionAppId).SingleAsync();

    private static FunctionAppSpec RevisionRequest() => new(
        new FunctionImageRequest("registry.example", "team/functions", "v1"),
        new FunctionAppConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretKey>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
        [
            new FunctionHandlerRequest(
                "webhook",
                4,
                new HttpFunctionTriggerRequest("orders", ["POST"], FunctionExposure.Internal)),
        ]);

    public enum Outage
    {
        Connection,
        Timeout,
        ServiceUnavailable,
    }
}
