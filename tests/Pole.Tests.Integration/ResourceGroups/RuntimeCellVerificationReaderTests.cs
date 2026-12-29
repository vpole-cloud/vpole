// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Functions.Application.Commands;
using k8s;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Events.Abstractions;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Runtime.Provisioning;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Events;
using Pole.Features.Functions.Runtime.Consumers;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Application.Reconciliation;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.ResultType;
using Pole.Testing.Kubernetes;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.FunctionApps;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;
using static Pole.Tests.Integration.FunctionApps.FunctionDeploymentStates;

namespace Pole.Tests.Integration.ResourceGroups;

/// <summary>Features that use a cell do not notice that it is being verified.</summary>
[Collection(IntegrationTestCollection.Global)]
public sealed class RuntimeCellVerificationReaderTests(
    MongoReplicaSetFixture fixture
) : RuntimeCellLifecycleTestBase(fixture, true), IIsolatedIntegrationTest
{
    [Fact]
    public async Task Deployment_is_applied_while_its_cell_is_verified()
    {
        var cell = await VerifyingCellAsync();
        var now = DateTime.UtcNow;
        var deployment = ResourceDeploymentFactory.Create(
            cell.TenantId,
            ResourceTypeId.Create("pole/test-resource"),
            "507f1f77bcf86cd799439062",
            cell.ResourceGroupId,
            cell.IsolationScopeId,
            ResolvedResourcePlacement.Create(
                cell.Id,
                cell.DeploymentTargetId,
                cell.KubernetesNamespace,
                1,
                1,
                null,
                ResolvedStorageConfiguration.Create("507f1f77bcf86cd799439069", "fast"),
                ResourceDeploymentTestData.Compute(),
                now),
            ResourcePlacementCapability.SingleTarget,
            true,
            ResourceDeploymentFactory.DefaultOptions with { CreatedAtUtc = now });
        await DbContext.ResourceDeployments.InsertOneAsync(deployment);
        var settings = new ResourceDeploymentSettings
        {
            ClaimLeaseSeconds = 30, InitialRetryDelaySeconds = 1, MaximumRetryDelaySeconds = 10,
        };
        using var metrics = new ResourceDeploymentMetrics();
        var completion = new ResourceDeploymentCompletionPersistence(
            DbContext.ResourceDeployments,
            (operation, ct) => DbContext.RunOutcomeInTransactionAsync(operation, cancellationToken: ct),
            (
                s, w,
                ct) => Fixture.StoreOutboxWrites(s, w, ct));
        var reconciler = new ResourceDeploymentReconciler(
            new ClaimResourceDeploymentOperation(
                DbContext.ResourceDeployments,
                settings,
                TimeProvider.System,
                new MongoRunTransaction(Fixture.Client),
                Fixture.StoreOutboxWrites).InvokeAsync,
            new PersistResourceDeploymentSuccessOperation(completion, TimeProvider.System).InvokeAsync,
            new PersistResourceDeploymentFailureOperation(
                completion,
                new ResourceDeploymentRetryDelayPolicy(settings),
                TimeProvider.System).InvokeAsync,
            Services.GetRequiredService<LoadResourcePlacement>(),
            _ => (new OkAdapter(), ResourcePlacementCapability.SingleTarget),
            (id, _) => Target(id),
            (_, _) => BaselineAsync(cell, Unit.Value),
            (_, _) => Task.FromResult<ReconcileResourceEgressPolicyOutcome>(new ResourceEgressPolicyApplied()),
            (
                _, _,
                _) => Task.FromResult<ReconcileResourceIngressPolicyOutcome>(new ResourceIngressPolicyApplied()),
            (
                _, _,
                _) => throw new InvalidOperationException("An apply must not remove network policies."),
            metrics,
            NullLogger<ResourceDeploymentReconciler>.Instance);

        await reconciler.HandleAsync(cell.TenantId, deployment.Id, cell.Id, 1, ResourceDeploymentOperation.Apply);

        var saved = await DbContext.ResourceDeployments.Find(item => item.Id == deployment.Id).SingleAsync();
        Assert.IsType<AppliedResourceDeploymentState>(saved.State);
    }

    [Fact]
    public async Task Function_revision_starts_while_its_cell_is_verified()
    {
        var created = await CreateFunctionAsync();
        await ChangeDeploymentAsync(created, Applied);
        var cell = await VerifyFunctionCellAsync(created);
        var api = new FakeKubernetesApi();
        using var client = api.CreateClient();
        var consumer = new FunctionRevisionCreatedConsumer(
            new MongoLoadFunctionRevisionProvisioningSubject(DbContext.FunctionApps, DbContext.FunctionRevisions)
                .InvokeAsync,
            Services.GetRequiredService<LoadFunctionAppById>(),
            Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>(),
            new FunctionResourcePlacementResolver(
                Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>()),
            Manager(client, cell),
            Services.GetRequiredService<FailFunctionRevision>(),
            Services.GetRequiredService<RecordFunctionRevisionStartFailure>(),
            [],
            NullLogger<FunctionRevisionCreatedConsumer>.Instance);
        await consumer.HandleAsync(
            new FunctionRevisionCreatedEvent(
                created.FunctionAppId,
                created.RevisionId,
                created.RevisionNumber,
                new FunctionPlacementSnapshot(
                    created.Placement.DeploymentId,
                    created.Placement.RuntimeCellId,
                    created.Placement.DeploymentTargetId),
                null!)
            {
                EventCore = EventCore.Create(Data.TenantId),
            });
        var revision = await DbContext.FunctionRevisions.Find(item => item.Id == created.RevisionId).SingleAsync();
        // The test has no provisioner, so a revision that passed the Kubernetes apply ends with this other code.
        Assert.Equal(
            "runtime-auth-unconfigured",
            revision.Status is FailedFunctionRevisionStatus failed
                ? failed.Failure.Code == "kubernetes-apply" ? failed.Failure.Message : failed.Failure.Code
                : revision.Status.GetType().Name);
    }

    [Fact]
    public async Task Function_starts_from_zero_while_its_cell_is_verified()
    {
        var created = await CreateFunctionAsync();
        await ChangeDeploymentAsync(created, Applied);
        var readyCell = await CellAsync(created.Placement.RuntimeCellId);
        await ReadyAsync(readyCell);
        readyCell = await CellAsync(readyCell.Id);
        var api = new FakeKubernetesApi();
        using var client = api.CreateClient();
        var app = await DbContext.FunctionApps.Find(item => item.Id == created.FunctionAppId).SingleAsync();
        var revision = await DbContext.FunctionRevisions.Find(item => item.Id == created.RevisionId).SingleAsync();
        var placement = (FunctionResourcePlacement)(await new FunctionResourcePlacementResolver(
                Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>()).ResolveForStartAsync(app))
            .Value!;
        var subject = new FunctionRevisionInKubernetes(app, revision, placement);
        var manager = Manager(client, readyCell);
        var applied = await manager.ApplyAsync(subject);
        Assert.IsType<FunctionRevisionKubernetesMutationCompleted>(applied.Value);
        await CreateRecoveryJob(readyCell.UpdatedAtUtc.AddMinutes(6)).RecoverAsync();

        var scaled = await manager.ScaleAsync(subject, 1, 1);
        Assert.Equal(
            "completed",
            scaled is FunctionRevisionKubernetesOperationError error ? error.Message() : "completed");
    }

    [Fact]
    public async Task Function_update_does_not_wait_while_the_cell_is_verified()
    {
        var created = await CreateFunctionAsync();
        await ChangeDeploymentAsync(created, Applied);
        (await Services.GetRequiredService<MarkFunctionRevisionReady>()(
            Data.TenantId,
            created.FunctionAppId,
            created.RevisionId)).RequireLifecycleSuccess();
        (await Services.GetRequiredService<PromoteFunctionRevision>()(
            Data.TenantId,
            created.FunctionAppId,
            created.RevisionId)).RequireLifecycleSuccess();
        await VerifyFunctionCellAsync(created);

        Services.ActAs(Data.User);
        (await Mediator.Send(
            new UpdateFunctionAppRequest(
                created.FunctionAppId,
                new UpdateFunctionAppRequestBody(RevisionRequest(), []),
                Data.TenantId,
                Data.User))).RequireSuccess();

        var deployment = await DbContext.ResourceDeployments
            .Find(item => item.Id == created.Placement.DeploymentId)
            .SingleAsync();
        var app = await DbContext.FunctionApps.Find(item => item.Id == created.FunctionAppId).SingleAsync();
        var serving = await new FunctionResourcePlacementResolver(
            Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>()).ResolveForServingAsync(app);
        Assert.Equal(
            "PendingResourceDeploymentState, FunctionResourcePlacement",
            $"{deployment.State.GetType().Name}, {serving.Value!.GetType().Name}");
    }

    private async Task<RuntimeCell> CellAsync(string id) =>
        await DbContext.RuntimeCells.Find(cell => cell.Id == id).SingleAsync();

    private async Task<RuntimeCell> VerifyingCellAsync()
    {
        var cell = await InsertCellAsync();
        await ReadyAsync(cell);
        await CreateRecoveryJob(InitialTime.AddMinutes(7)).RecoverAsync();
        return await CellAsync(cell.Id);
    }

    private async Task ReadyAsync(RuntimeCell cell) => await DbContext.RuntimeCells.ReplaceOneAsync(
        item => item.Id == cell.Id,
        cell.MarkReady(cell.DesiredGeneration, cell.UpdatedAtUtc.AddSeconds(1)));

    private async Task<RuntimeCell> VerifyFunctionCellAsync(CreateFunctionAppResponse created)
    {
        var cell = await CellAsync(created.Placement.RuntimeCellId);
        await ReadyAsync(cell);
        await CreateRecoveryJob(cell.UpdatedAtUtc.AddMinutes(6)).RecoverAsync();
        return await CellAsync(cell.Id);
    }

    private Task<EnsureRuntimeCellIngressBaselineOutcome> BaselineAsync(
        RuntimeCell cell,
        RuntimeCellEnsureOutcome outcome) => new KubernetesEnsureRuntimeCellIngressBaseline(
        CreateLifecyclePersistence(DateTime.UtcNow),
        (_, _) => Task.FromResult(outcome)).InvokeAsync(
        cell.TenantId,
        cell.Id,
        cell.DeploymentTargetId,
        cell.KubernetesNamespace);

    private FunctionRevisionKubernetesManager Manager(IKubernetes client, RuntimeCell cell) => new(
        new FixedKubernetesClientProvider(client),
        (id, _) => Target(id),
        (_, _) => new KubernetesEnsureRuntimeCellIngressBaseline(
                CreateLifecyclePersistence(DateTime.UtcNow),
                new KubernetesRuntimeCellNamespaceManager(new FixedKubernetesClientProvider(client)).EnsureCreatedAsync)
            .InvokeAsync(cell.TenantId, cell.Id, cell.DeploymentTargetId, cell.KubernetesNamespace),
        [],
        new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new NetworkPolicyWaitOptions()));

    private static Task<LookupDeploymentTargetOutcome> Target(string id)
    {
        var target = DeploymentTargetNetworkPolicyTests.Target().ToLookupDto();
        return Task.FromResult(
            new LookupDeploymentTargetOutcome(
                target with
                {
                    Id = id,
                    Enabled = true,
                    NetworkPolicy = new DeploymentTargetNetworkPolicyDto(
                        NetworkPolicyEnforcementStatus.Unknown,
                        NetworkPolicyReadiness.EnforcementAttested,
                        NetworkPolicyReason.EnforcementNotEstablished,
                        DateTime.UnixEpoch,
                        NetworkPolicyEvidenceSource.OperatorAttestation,
                        OverrideEnabled: false,
                        EnforcedFromPodStart: false),
                    WorkloadConfiguration = target.WorkloadConfiguration with
                    {
                        NetworkSources = new DeploymentTargetNetworkSourcesDto(
                            ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty.Add(
                                "functions/gateway",
                                new DeploymentTargetCidrNetworkSourceDto("192.0.2.9/32"))),
                    },
                }));
    }

    private async Task<CreateFunctionAppResponse> CreateFunctionAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        return (await Mediator.Send(
            new CreateFunctionAppRequest(
                new CreateFunctionAppRequestBody(
                    "verified-cell",
                    $"verified-cell-{Data.TenantId}",
                    group.Id,
                    RevisionRequest(),
                    []),
                Data.TenantId,
                Data.User))).RequireSuccess();
    }

    private async Task ChangeDeploymentAsync(
        CreateFunctionAppResponse created,
        Func<ResourceDeployment, ResourceDeployment> change)
    {
        var current = await DbContext.ResourceDeployments
            .Find(item => item.Id == created.Placement.DeploymentId)
            .SingleAsync();
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == current.Id, change(current));
    }

    private static FunctionRevisionRequest RevisionRequest() => new(
        new FunctionImageRequest("registry.example", "team/functions", "v1"),
        new FunctionConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretReference>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
        [
            new FunctionHandlerRequest(
                "webhook",
                4,
                new HttpFunctionTriggerRequest("orders", ["POST"], FunctionExposure.Internal)),
        ]);

    private sealed class OkAdapter : IResourceDeploymentAdapter
    {
        public Task<ResourceDeploymentAdapterResult> ApplyAsync(
            ResourceDeploymentReconciliationContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ResourceDeploymentAdapterResult>(ResourceDeploymentAdapterResult.Succeeded.Create());

        public Task<ResourceDeploymentAdapterResult> DeleteAsync(
            ResourceDeploymentReconciliationContext context,
            CancellationToken cancellationToken = default) => ApplyAsync(context, cancellationToken);
    }
}
