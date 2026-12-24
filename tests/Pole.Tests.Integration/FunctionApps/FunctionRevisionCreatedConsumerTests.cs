// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using k8s;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.Events.Abstractions;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Runtime.Provisioning;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Events;
using Pole.Features.Functions.Runtime.Activation;
using Pole.Features.Functions.Runtime.Agent;
using Pole.Features.Functions.Runtime.Consumers;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Provisioning;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceDeployments.Events;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Functions.Protocol;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.Infrastructure;
using Xunit;
using static Pole.Tests.Integration.FunctionApps.FunctionDeploymentStates;

namespace Pole.Tests.Integration.FunctionApps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class FunctionRevisionCreatedConsumerTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    [Theory]
    [InlineData(NetworkPolicyEnforcement.Unknown, false)]
    [InlineData(NetworkPolicyEnforcement.Unsupported, false)]
    [InlineData(NetworkPolicyEnforcement.Supported, true)]
    public async Task Applied_placement_does_not_bypass_revoked_or_rotated_target(
        NetworkPolicyEnforcement enforcement,
        bool rotateCredentials)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(
            new CreateFunctionAppRequest(
                new CreateFunctionAppRequestBody(
                    "revoked-functions",
                    $"revoked-functions-{Data.TenantId}",
                    group.Id,
                    RevisionRequest(),
                    []),
                Data.TenantId, Data.User))).RequireSuccess();
        var target = DeploymentTargetNetworkPolicyTests.Attest(
            DeploymentTargetNetworkPolicyTests.Target() with { Id = created.Placement.DeploymentTargetId },
            enforcement,
            false);
        if (rotateCredentials)
            target = target.ReplaceConnectionCredential(
                target.ClusterIdentity,
                DeploymentTargetConnectionFactory.CreateInCluster(2),
                target.UpdatedAtUtc.AddMinutes(1));
        Assert.Equal(NetworkPolicyReadiness.EnforcementRequired, target.ToNetworkPolicyDto().Readiness);
        var provider = new NoCallsKubernetesProvider();
        var manager = new FunctionRevisionKubernetesManager(
            provider,
            (id, ct) => Task.FromResult(new LookupDeploymentTargetOutcome(target.ToLookupDto())),
            (request, ct) =>
                Task.FromResult<EnsureRuntimeCellIngressBaselineOutcome>(new RuntimeCellIngressBaselineReady()),
            [],
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
        var loadPlacement = Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>();
        var resolver = new FunctionResourcePlacementResolver(async (request, ct) =>
        {
            var placement = await loadPlacement(
                new LoadExactResourceDeploymentRuntimePlacementRequest(
                    TenantId: request.TenantId,
                    ResourceType: request.ResourceType,
                    ResourceId: request.ResourceId,
                    DeploymentId: request.DeploymentId),
                cancellationToken: ct);
            Assert.NotNull(placement);
            return placement with { Status = ResourceDeploymentStatus.Applied, ServesAppliedGeneration = true };
        });
        var consumer = new FunctionRevisionCreatedConsumer(
            new MongoLoadFunctionRevisionProvisioningSubject(DbContext.FunctionApps, DbContext.FunctionRevisions)
                .InvokeAsync,
            Services.GetRequiredService<LoadFunctionAppById>(),
            Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>(),
            resolver,
            manager,
            Services.GetRequiredService<FailFunctionRevision>(),
            [],
            NullLogger<FunctionRevisionCreatedConsumer>.Instance);
        await consumer.HandleAsync(
            new FunctionRevisionCreatedEvent(
                created.FunctionAppId,
                created.RevisionId,
                created.RevisionNumber,
                Placement(created),
                null!)
            {
                EventCore = EventCore.Create(Data.TenantId),
            });
        Assert.Equal(0, provider.Calls);
        var revision = await DbContext.FunctionRevisions.Find(item => item.Id == created.RevisionId).SingleAsync();
        Assert.Equal("kubernetes-apply", Assert.IsType<FailedFunctionRevisionStatus>(revision.Status).Failure.Code);
    }

    [Fact]
    public async Task Failed_kubernetes_apply_marks_revision_failed_and_redelivery_is_a_noop()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(
            new CreateFunctionAppRequest(
                new CreateFunctionAppRequestBody(
                    "consumer-functions",
                    $"consumer-functions-{Data.TenantId}",
                    group.Id,
                    RevisionRequest(),
                    []),
                Data.TenantId, Data.User))).RequireSuccess();
        var manager = new RecordingKubernetesManager(
            new FunctionRevisionKubernetesOperationError(
                new FunctionRevisionKubernetesOperationRejected("Kubernetes rejected the manifest.")));
        var consumer = new FunctionRevisionCreatedConsumer(
            new MongoLoadFunctionRevisionProvisioningSubject(DbContext.FunctionApps, DbContext.FunctionRevisions)
                .InvokeAsync,
            Services.GetRequiredService<LoadFunctionAppById>(),
            Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>(),
            new FixedPlacementResolver(),
            manager,
            Services.GetRequiredService<FailFunctionRevision>(),
            [],
            NullLogger<FunctionRevisionCreatedConsumer>.Instance);
        var message = new FunctionRevisionCreatedEvent(
            created.FunctionAppId,
            created.RevisionId,
            created.RevisionNumber,
            Placement(created),
            null!)
        {
            EventCore = EventCore.Create(Data.TenantId),
        };

        await consumer.HandleAsync(message);
        await consumer.HandleAsync(message);

        Assert.Equal(1, manager.ApplyCalls);
        var revision = await DbContext.FunctionRevisions
            .Find(candidate => candidate.Id == created.RevisionId)
            .SingleAsync();
        var failed = Assert.IsType<FailedFunctionRevisionStatus>(revision.Status);
        Assert.Equal("kubernetes-apply", failed.Failure.Code);
        var app = await DbContext.FunctionApps.Find(candidate => candidate.Id == created.FunctionAppId).SingleAsync();
        Assert.Null(app.PendingRevisionId);
        Assert.Equal(FunctionAppStatus.Failed, app.Status);
    }

    [Fact]
    public async Task Missing_runtime_authentication_fails_closed_after_manifest_apply()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(
            new CreateFunctionAppRequest(
                new CreateFunctionAppRequestBody(
                    "unconfigured-runtime-functions",
                    $"unconfigured-runtime-functions-{Data.TenantId}",
                    group.Id,
                    RevisionRequest(),
                    []),
                Data.TenantId, Data.User))).RequireSuccess();
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var consumer = new FunctionRevisionCreatedConsumer(
            new MongoLoadFunctionRevisionProvisioningSubject(DbContext.FunctionApps, DbContext.FunctionRevisions)
                .InvokeAsync,
            Services.GetRequiredService<LoadFunctionAppById>(),
            Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>(),
            new FixedPlacementResolver(),
            manager,
            Services.GetRequiredService<FailFunctionRevision>(),
            [],
            NullLogger<FunctionRevisionCreatedConsumer>.Instance);
        var message = new FunctionRevisionCreatedEvent(
            created.FunctionAppId,
            created.RevisionId,
            created.RevisionNumber,
            Placement(created),
            null!)
        {
            EventCore = EventCore.Create(Data.TenantId),
        };

        await consumer.HandleAsync(message);

        var revision = await DbContext.FunctionRevisions
            .Find(candidate => candidate.Id == created.RevisionId)
            .SingleAsync();
        var failed = Assert.IsType<FailedFunctionRevisionStatus>(revision.Status);
        Assert.Equal("runtime-auth-unconfigured", failed.Failure.Code);
        Assert.Equal(1, manager.ApplyCalls);
    }

    [Fact]
    public async Task Ready_revision_redelivery_resumes_provisioner_without_reapplying_manifest()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(
            new CreateFunctionAppRequest(
                new CreateFunctionAppRequestBody(
                    "ready-redelivery-functions",
                    $"ready-redelivery-functions-{Data.TenantId}",
                    group.Id,
                    RevisionRequest(),
                    []),
                Data.TenantId, Data.User))).RequireSuccess();
        var markReady = Services.GetRequiredService<MarkFunctionRevisionReady>();
        var fail = Services.GetRequiredService<FailFunctionRevision>();
        (await markReady(Data.TenantId, created.FunctionAppId, created.RevisionId)).RequireLifecycleSuccess();
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var provisioner = new RecordingProvisioner();
        var consumer = new FunctionRevisionCreatedConsumer(
            new MongoLoadFunctionRevisionProvisioningSubject(DbContext.FunctionApps, DbContext.FunctionRevisions)
                .InvokeAsync,
            Services.GetRequiredService<LoadFunctionAppById>(),
            Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>(),
            new FixedPlacementResolver(),
            manager,
            fail,
            [provisioner],
            NullLogger<FunctionRevisionCreatedConsumer>.Instance);
        var message = new FunctionRevisionCreatedEvent(
            created.FunctionAppId,
            created.RevisionId,
            created.RevisionNumber,
            Placement(created),
            null!)
        {
            EventCore = EventCore.Create(Data.TenantId),
        };

        await consumer.HandleAsync(message);

        Assert.Equal(0, manager.ApplyCalls);
        Assert.IsType<ReadyFunctionRevisionStatus>(Assert.IsType<FunctionRevision>(provisioner.Revision).Status);
    }

    [Fact]
    public async Task Ready_revision_without_runtime_authentication_is_stopped_before_failure()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(
            new CreateFunctionAppRequest(
                new CreateFunctionAppRequestBody(
                    "ready-unconfigured-functions",
                    $"ready-unconfigured-functions-{Data.TenantId}",
                    group.Id,
                    RevisionRequest(),
                    []),
                Data.TenantId, Data.User))).RequireSuccess();
        var markReady = Services.GetRequiredService<MarkFunctionRevisionReady>();
        var fail = Services.GetRequiredService<FailFunctionRevision>();
        (await markReady(Data.TenantId, created.FunctionAppId, created.RevisionId)).RequireLifecycleSuccess();
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var consumer = new FunctionRevisionCreatedConsumer(
            new MongoLoadFunctionRevisionProvisioningSubject(DbContext.FunctionApps, DbContext.FunctionRevisions)
                .InvokeAsync,
            Services.GetRequiredService<LoadFunctionAppById>(),
            Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>(),
            new FixedPlacementResolver(),
            manager,
            fail,
            [],
            NullLogger<FunctionRevisionCreatedConsumer>.Instance);
        var message = new FunctionRevisionCreatedEvent(
            created.FunctionAppId,
            created.RevisionId,
            created.RevisionNumber,
            Placement(created),
            null!)
        {
            EventCore = EventCore.Create(Data.TenantId),
        };

        await consumer.HandleAsync(message);

        Assert.Equal([0], manager.BootstrapScaleRequests);
        var revision = await DbContext.FunctionRevisions
            .Find(candidate => candidate.Id == created.RevisionId)
            .SingleAsync();
        Assert.IsType<FailedFunctionRevisionStatus>(revision.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runtime_dependency_restoration_replays_same_pending_revision(bool secretProjectionPending)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(
            new CreateFunctionAppRequest(
                new CreateFunctionAppRequestBody(
                    "restored-gateway-functions",
                    $"restored-gateway-functions-{Data.TenantId}",
                    group.Id,
                    RevisionRequest(),
                    []),
                Data.TenantId, Data.User))).RequireSuccess();
        FunctionRevisionKubernetesOperationError dependencyFailure = secretProjectionPending
            ? new FunctionRevisionSecretsUnavailable("Secret projection is not ready.")
            : new FunctionRevisionGatewaySourceUnavailable("The Function gateway source is not configured.");
        var manager = new RecordingKubernetesManager(dependencyFailure);
        var consumer = new FunctionRevisionCreatedConsumer(
            new MongoLoadFunctionRevisionProvisioningSubject(DbContext.FunctionApps, DbContext.FunctionRevisions)
                .InvokeAsync,
            Services.GetRequiredService<LoadFunctionAppById>(),
            AppliedPlacement(created),
            new FixedPlacementResolver(),
            manager,
            Services.GetRequiredService<FailFunctionRevision>(),
            [
                new CompletingProvisioner(
                    Services.GetRequiredService<MarkFunctionRevisionReady>(),
                    Services.GetRequiredService<PromoteFunctionRevision>()),
            ],
            NullLogger<FunctionRevisionCreatedConsumer>.Instance);
        var createdEvent = new FunctionRevisionCreatedEvent(
            created.FunctionAppId,
            created.RevisionId,
            created.RevisionNumber,
            Placement(created),
            null!)
        {
            EventCore = EventCore.Create(Data.TenantId),
        };

        await consumer.HandleAsync(createdEvent);
        var pending = await DbContext.FunctionRevisions
            .Find(candidate => candidate.Id == created.RevisionId)
            .SingleAsync();
        Assert.IsType<ProvisioningFunctionRevisionStatus>(pending.Status);
        var waitingApp = await DbContext.FunctionApps.Find(item => item.Id == created.FunctionAppId).SingleAsync();
        Assert.Equal(created.RevisionId, waitingApp.PendingRevisionId);
        Assert.Null(waitingApp.ActiveRevisionId);
        manager.ApplyResult = new FunctionRevisionKubernetesMutationCompleted();

        await consumer.HandleAppliedAsync(AppliedEvent(created));

        Assert.Equal(2, manager.ApplyCalls);
        var revision = await DbContext.FunctionRevisions
            .Find(candidate => candidate.Id == created.RevisionId)
            .SingleAsync();
        Assert.IsType<ActiveFunctionRevisionStatus>(revision.Status);
        var app = await DbContext.FunctionApps.Find(candidate => candidate.Id == created.FunctionAppId).SingleAsync();
        Assert.Null(app.PendingRevisionId);
        Assert.Equal(created.RevisionId, app.ActiveRevisionId);
        Assert.Equal(2, app.NextRevisionNumber);
        Assert.Equal(
            1,
            await DbContext.FunctionRevisions.CountDocumentsAsync(item => item.FunctionAppId == created.FunctionAppId));
    }

    [Theory]
    [InlineData(FunctionAppDesiredState.Deleting)]
    [InlineData(FunctionAppDesiredState.Prepared)]
    public async Task Events_do_not_replay_stale_generation_or_inert_app(FunctionAppDesiredState inertState)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(
            new CreateFunctionAppRequest(
                new CreateFunctionAppRequestBody(
                    "stale-gateway-functions",
                    $"stale-gateway-functions-{Data.TenantId}",
                    group.Id,
                    RevisionRequest(),
                    []),
                Data.TenantId, Data.User))).RequireSuccess();
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var loadApp = Services.GetRequiredService<LoadFunctionAppById>();
        var consumer = new FunctionRevisionCreatedConsumer(
            new MongoLoadFunctionRevisionProvisioningSubject(DbContext.FunctionApps, DbContext.FunctionRevisions)
                .InvokeAsync,
            loadApp,
            AppliedPlacement(created),
            new FixedPlacementResolver(),
            manager,
            Services.GetRequiredService<FailFunctionRevision>(),
            [new RecordingProvisioner()],
            NullLogger<FunctionRevisionCreatedConsumer>.Instance);

        await consumer.HandleAppliedAsync(AppliedEvent(created) with { Generation = 2 });
        await DbContext.FunctionApps.UpdateOneAsync(
            item => item.Id == created.FunctionAppId,
            Builders<FunctionApp>.Update.Set(item => item.DesiredState, inertState));
        await consumer.HandleAppliedAsync(AppliedEvent(created));
        await consumer.HandleAsync(
            new FunctionRevisionCreatedEvent(
                created.FunctionAppId,
                created.RevisionId,
                created.RevisionNumber,
                Placement(created),
                null!)
            {
                EventCore = EventCore.Create(Data.TenantId),
            });
        await consumer.HandleAppliedAsync(
            AppliedEvent(created) with
            {
                EventCore = EventCore.Create("other-tenant"),
            });

        Assert.Equal(0, manager.ApplyCalls);
        var revision = await DbContext.FunctionRevisions
            .Find(candidate => candidate.Id == created.RevisionId)
            .SingleAsync();
        Assert.IsType<ProvisioningFunctionRevisionStatus>(revision.Status);
    }

    [Fact]
    public async Task Created_event_before_the_deployment_is_applied_waits_for_the_applied_event()
    {
        var created = await CreateAsync("early-created");
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var consumer = StartingConsumer(manager);

        await consumer.HandleAsync(CreatedEvent(created));

        Assert.Equal(0, manager.ApplyCalls);
        Assert.IsType<ProvisioningFunctionRevisionStatus>((await RevisionAsync(created)).Status);

        await ChangeDeploymentAsync(created, Applied);
        await consumer.HandleAppliedAsync(AppliedEvent(created));

        Assert.Equal(1, manager.ApplyCalls);
        Assert.IsType<ActiveFunctionRevisionStatus>((await RevisionAsync(created)).Status);
    }

    [Fact]
    public async Task Applied_event_before_the_created_event_starts_the_revision_once()
    {
        var created = await CreateAsync("late-created");
        await ChangeDeploymentAsync(created, Applied);
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var consumer = StartingConsumer(manager);

        await consumer.HandleAppliedAsync(AppliedEvent(created));
        await consumer.HandleAsync(CreatedEvent(created));

        Assert.Equal(1, manager.ApplyCalls);
        Assert.IsType<ActiveFunctionRevisionStatus>((await RevisionAsync(created)).Status);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Verification_of_the_applied_generation_does_not_delay_a_revision(bool appliedEvent, bool claimed)
    {
        var created = await CreateAsync("verified-start");
        await ChangeDeploymentAsync(created, Applied);
        await ChangeDeploymentAsync(
            created,
            deployment => claimed
                ? Claimed(deployment.RequestVerification(DateTime.UtcNow))
                : deployment.RequestVerification(DateTime.UtcNow));
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var consumer = StartingConsumer(manager);

        if (appliedEvent)
            await consumer.HandleAppliedAsync(AppliedEvent(created));
        else
            await consumer.HandleAsync(CreatedEvent(created));

        Assert.IsType<ActiveFunctionRevisionStatus>((await RevisionAsync(created)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handler_overtaken_by_another_one_leaves_the_revision_running(bool ownAttemptFails)
    {
        var created = await CreateAsync(
            "overtaken",
            RevisionRequest() with { Scaling = new FunctionScalingPolicy(1, 5, 4, 8, 60, 30) });
        await ChangeDeploymentAsync(created, Applied);
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var markReady = Services.GetRequiredService<MarkFunctionRevisionReady>();
        var promote = Services.GetRequiredService<PromoteFunctionRevision>();
        var provisioner = new FunctionRevisionProvisioner(
            new SingleEndpointActivator(),
            new OvertakenAgentClient(
                async () =>
                {
                    (await markReady(Data.TenantId, created.FunctionAppId, created.RevisionId))
                        .RequireLifecycleSuccess();
                    (await promote(Data.TenantId, created.FunctionAppId, created.RevisionId)).RequireLifecycleSuccess();
                },
                ownAttemptFails),
            manager,
            markReady,
            promote,
            NullLogger<FunctionRevisionProvisioner>.Instance);

        await Consumer(manager, provisioner).HandleAsync(CreatedEvent(created));

        if (!ownAttemptFails)
            Assert.DoesNotContain(0, manager.BootstrapScaleRequests);
        Assert.IsType<ActiveFunctionRevisionStatus>((await RevisionAsync(created)).Status);
        Assert.Equal(FunctionAppStatus.Ready, (await AppAsync(created)).Status);
    }

    [Fact]
    public async Task Handlers_that_fail_the_same_revision_together_end_without_an_error()
    {
        var created = await CreateAsync("failed-together");
        await ChangeDeploymentAsync(created, Applied);
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var consumer = Consumer(manager, new FailingTogetherProvisioner(handlers: 2));

        await Task.WhenAll(
            consumer.HandleAsync(CreatedEvent(created)),
            consumer.HandleAppliedAsync(AppliedEvent(created)));

        await AssertFailedAsync(created, "activation");
        Assert.Equal(
            1L,
            await DbContext.CountOutboxMessagesAsync(Data.TenantId, "pole.functions/v1/function-revision-failed"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Placement_that_can_never_match_fails_the_revision(bool deploymentMissing)
    {
        var created = await CreateAsync("mismatched");
        if (deploymentMissing)
            await DbContext.ResourceDeployments.DeleteOneAsync(item => item.Id == created.Placement.DeploymentId);
        else
            await ChangeDeploymentAsync(
                created,
                deployment => deployment with { RuntimeCellId = "507f1f77bcf86cd799439077" });
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());

        await StartingConsumer(manager).HandleAsync(CreatedEvent(created));

        Assert.Equal(0, manager.ApplyCalls);
        await AssertFailedAsync(created, "placement-mismatch");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Permanent_deployment_failure_fails_the_waiting_revision(bool createdEventFirst)
    {
        var created = await CreateAsync("permanently-failed");
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var consumer = StartingConsumer(manager);
        if (createdEventFirst)
            await consumer.HandleAsync(CreatedEvent(created));
        await ChangeDeploymentAsync(created, deployment => Failed(deployment, retryable: false));

        await consumer.HandleFailedAsync(FailedEvent(created, retryable: false));
        if (!createdEventFirst)
            await consumer.HandleAsync(CreatedEvent(created));

        Assert.Equal(0, manager.ApplyCalls);
        await AssertFailedAsync(created, "resource-deployment");
        // A pending revision rejects every update, so the app must be free again.
        (await Mediator.Send(
            new UpdateFunctionAppRequest(
                created.FunctionAppId,
                new UpdateFunctionAppRequestBody(RevisionRequest(), []),
                Data.TenantId,
                Data.User))).RequireSuccess();
    }

    [Fact]
    public async Task Only_the_current_permanent_apply_failure_fails_the_waiting_revision()
    {
        var created = await CreateAsync("still-waiting");
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var consumer = StartingConsumer(manager);
        await ChangeDeploymentAsync(created, deployment => Failed(deployment, retryable: true));

        await consumer.HandleFailedAsync(FailedEvent(created, retryable: true));
        await consumer.HandleFailedAsync(FailedEvent(created, retryable: false) with { Generation = 2 });
        await consumer.HandleFailedAsync(FailedEvent(created, retryable: false) with { Operation = "Delete" });
        await consumer.HandleFailedAsync(
            FailedEvent(created, retryable: false) with { EventCore = EventCore.Create("other-tenant") });

        Assert.IsType<ProvisioningFunctionRevisionStatus>((await RevisionAsync(created)).Status);

        await ChangeDeploymentAsync(created, deployment => Applied(deployment.Retry(DateTime.UtcNow)));
        await consumer.HandleAppliedAsync(AppliedEvent(created));

        Assert.IsType<ActiveFunctionRevisionStatus>((await RevisionAsync(created)).Status);
    }

    private async Task<CreateFunctionAppResponse> CreateAsync(string name, FunctionRevisionRequest? spec = null)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        return (await Mediator.Send(
            new CreateFunctionAppRequest(
                new CreateFunctionAppRequestBody(
                    name,
                    $"{name}-{Data.TenantId}",
                    group.Id,
                    spec ?? RevisionRequest(),
                    []),
                Data.TenantId,
                Data.User))).RequireSuccess();
    }

    /// <summary>A consumer that reads the stored deployment, with a provisioner that promotes the revision.</summary>
    private FunctionRevisionCreatedConsumer StartingConsumer(RecordingKubernetesManager manager) => Consumer(
        manager,
        new CompletingProvisioner(
            Services.GetRequiredService<MarkFunctionRevisionReady>(),
            Services.GetRequiredService<PromoteFunctionRevision>()));

    private FunctionRevisionCreatedConsumer Consumer(
        RecordingKubernetesManager manager,
        IFunctionRevisionProvisioner provisioner)
    {
        var loadPlacement = Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>();
        return new FunctionRevisionCreatedConsumer(
            new MongoLoadFunctionRevisionProvisioningSubject(DbContext.FunctionApps, DbContext.FunctionRevisions)
                .InvokeAsync,
            Services.GetRequiredService<LoadFunctionAppById>(),
            loadPlacement,
            new FunctionResourcePlacementResolver(loadPlacement),
            manager,
            Services.GetRequiredService<FailFunctionRevision>(),
            [provisioner],
            NullLogger<FunctionRevisionCreatedConsumer>.Instance);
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

    private Task<FunctionApp> AppAsync(CreateFunctionAppResponse created) =>
        DbContext.FunctionApps.Find(item => item.Id == created.FunctionAppId).SingleAsync();

    private Task<FunctionRevision> RevisionAsync(CreateFunctionAppResponse created) =>
        DbContext.FunctionRevisions.Find(item => item.Id == created.RevisionId).SingleAsync();

    private async Task AssertFailedAsync(CreateFunctionAppResponse created, string code)
    {
        var failed = Assert.IsType<FailedFunctionRevisionStatus>((await RevisionAsync(created)).Status);
        Assert.Equal(code, failed.Failure.Code);
        var app = await AppAsync(created);
        Assert.Null(app.PendingRevisionId);
        Assert.Equal(FunctionAppStatus.Failed, app.Status);
    }

    private FunctionRevisionCreatedEvent CreatedEvent(CreateFunctionAppResponse created) => new(
        created.FunctionAppId,
        created.RevisionId,
        created.RevisionNumber,
        Placement(created),
        null!)
    {
        EventCore = EventCore.Create(Data.TenantId),
    };

    private ResourceDeploymentFailedEvent FailedEvent(CreateFunctionAppResponse created, bool retryable) => new(
        created.Placement.DeploymentId,
        FunctionResourceDeployment.ResourceType.Value,
        created.FunctionAppId,
        created.Placement.RuntimeCellId,
        1,
        "Apply",
        "TestFailure",
        retryable)
    {
        EventCore = EventCore.Create(Data.TenantId),
    };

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

    private static FunctionPlacementSnapshot Placement(CreateFunctionAppResponse created) => new(
        created.Placement.DeploymentId,
        created.Placement.RuntimeCellId,
        created.Placement.DeploymentTargetId);

    private LoadExactResourceDeploymentRuntimePlacement AppliedPlacement(CreateFunctionAppResponse created) =>
        (request, ct) => Task.FromResult<ResourceDeploymentRuntimePlacementDto?>(
            request.TenantId == Data.TenantId && request.ResourceType == FunctionResourceDeployment.ResourceType &&
            request.ResourceId == created.FunctionAppId && request.DeploymentId == created.Placement.DeploymentId
                ? new ResourceDeploymentRuntimePlacementDto(
                    request.DeploymentId,
                    request.ResourceId,
                    created.Placement.RuntimeCellId,
                    created.Placement.DeploymentTargetId,
                    "functions",
                    1,
                    1,
                    null!,
                    ResourceDeploymentStatus.Applied,
                    ResourceDeploymentDesiredOperation.Apply,
                    "test-scope",
                    true)
                : null);

    private ResourceDeploymentAppliedEvent AppliedEvent(CreateFunctionAppResponse created) => new(
        created.Placement.DeploymentId,
        FunctionResourceDeployment.ResourceType.Value,
        created.FunctionAppId,
        created.Placement.RuntimeCellId,
        1)
    {
        EventCore = EventCore.Create(Data.TenantId),
    };

    private sealed class NoCallsKubernetesProvider : IKubernetesClientProvider
    {
        public int Calls { get; private set; }

        public Task<IKubernetes> GetAsync(string deploymentTargetId, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("A revoked target must not reach Kubernetes.");
        }

        public Task<IKubernetes> GetForCleanupAsync(
            string deploymentTargetId,
            CancellationToken cancellationToken = default) => GetAsync(deploymentTargetId, cancellationToken);

        public Task<IKubernetes> GetDefaultAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Default target must not be used.");
    }

    private sealed class FixedPlacementResolver : IFunctionResourcePlacementResolver
    {
        public Task<FunctionResourcePlacementOutcome> ResolveForStartAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) => ResolveForServingAsync(app, cancellationToken);

        public Task<FunctionResourcePlacementOutcome> ResolveForServingAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) => Task.FromResult<FunctionResourcePlacementOutcome>(
            new FunctionResourcePlacement(
                app.Placement.ResourceDeploymentId,
                app.Placement.RuntimeCellId,
                app.Placement.DeploymentTargetId,
                "functions",
                "507f1f77bcf86cd799439044"));
    }

    private sealed class RecordingKubernetesManager(
        FunctionRevisionKubernetesMutationOutcome applyResult
    ) : IFunctionRevisionKubernetesManager
    {
        public int ApplyCalls { get; private set; }
        public FunctionRevisionKubernetesMutationOutcome ApplyResult { get; set; } = applyResult;
        public List<int> BootstrapScaleRequests { get; } = [];

        public Task<FunctionRevisionKubernetesMutationOutcome> ApplyAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default)
        {
            ApplyCalls++;
            return Task.FromResult(ApplyResult);
        }

        public Task<FunctionRevisionKubernetesMutationOutcome> DeleteAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<FunctionRevisionKubernetesMutationOutcome>(
                new FunctionRevisionKubernetesMutationCompleted());

        public Task<FunctionRevisionKubernetesMutationOutcome> ScaleProvisioningAsync(
            FunctionRevisionInKubernetes revision,
            int replicas,
            CancellationToken cancellationToken = default)
        {
            BootstrapScaleRequests.Add(replicas);
            return Task.FromResult<FunctionRevisionKubernetesMutationOutcome>(
                new FunctionRevisionKubernetesMutationCompleted());
        }

        public Task<FunctionRevisionKubernetesMutationOutcome> ScaleAsync(
            FunctionRevisionInKubernetes revision,
            int replicas,
            long coordinationGeneration,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionReplicaStateOutcome> ReadReplicaStateAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<FunctionReplicaStateOutcome>(new FunctionReplicaState(0, 0, 0));
    }

    private sealed class RecordingProvisioner : IFunctionRevisionProvisioner
    {
        public FunctionRevision? Revision { get; private set; }

        public Task<FunctionRevisionProvisioningOutcome> ProvisionAsync(
            FunctionRevisionInKubernetes subject,
            CancellationToken cancellationToken)
        {
            Revision = subject.Revision;
            return Task.FromResult<FunctionRevisionProvisioningOutcome>(new FunctionRevisionProvisioningCompleted());
        }
    }

    private sealed class CompletingProvisioner(
        MarkFunctionRevisionReady markReady,
        PromoteFunctionRevision promote
    ) : IFunctionRevisionProvisioner
    {
        public async Task<FunctionRevisionProvisioningOutcome> ProvisionAsync(
            FunctionRevisionInKubernetes subject,
            CancellationToken cancellationToken)
        {
            (await markReady(subject.App.TenantId, subject.App.Id, subject.Revision.Id, cancellationToken))
                .RequireLifecycleSuccess();
            (await promote(subject.App.TenantId, subject.App.Id, subject.Revision.Id, cancellationToken))
                .RequireLifecycleSuccess();
            return new FunctionRevisionProvisioningCompleted();
        }
    }

    /// <summary>Holds every handler until all of them have the same activation failure.</summary>
    private sealed class FailingTogetherProvisioner(
        int handlers
    ) : IFunctionRevisionProvisioner
    {
        private readonly TaskCompletionSource allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrived;

        public async Task<FunctionRevisionProvisioningOutcome> ProvisionAsync(
            FunctionRevisionInKubernetes subject,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref arrived) == handlers)
                allArrived.SetResult();
            await allArrived.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return new FunctionRevisionProvisioningFailed("activation", "The revision did not start.");
        }
    }

    private sealed class SingleEndpointActivator : IFunctionRevisionActivator
    {
        public Task<FunctionRevisionActivationOutcome> EnsureActiveAsync(
            FunctionRevisionInKubernetes subject,
            CancellationToken cancellationToken = default,
            bool forceScaleFence = false) => Task.FromResult<FunctionRevisionActivationOutcome>(
            new FunctionEndpointSnapshot(
                new FunctionServiceKey(subject.Placement.DeploymentTargetId, subject.Namespace, subject.ServiceName),
                [new FunctionEndpoint("10.0.0.1", 8080, "pod-1")],
                DateTimeOffset.UtcNow));
    }

    /// <summary>Another handler finishes the same revision while this one validates the Agent.</summary>
    private sealed class OvertakenAgentClient(
        Func<Task> otherHandler,
        bool ownAttemptFails
    ) : IFunctionAgentClient
    {
        public async Task<FunctionAgentProtocolResponse<FunctionAgentMetadataResponse>> GetMetadataAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            CancellationToken cancellationToken)
        {
            await otherHandler();
            return new FunctionAgentProtocolResponse<FunctionAgentMetadataResponse>(
                HttpStatusCode.OK,
                new FunctionAgentMetadataResponse(
                    PoleFunctionProtocol.Version,
                    "test-runtime",
                    ownAttemptFails ? "another-pod" : "pod-1",
                    app.Id,
                    revision.Id,
                    FunctionAgentLifecycleState.Accepting,
                    [new FunctionHandlerMetadata("webhook", FunctionTriggerKind.Http, 4)]),
                null);
        }

        public Task<FunctionAgentProtocolResponse<FunctionAgentStatusResponse>> GetStatusAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            CancellationToken cancellationToken) => throw new NotSupportedException();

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
}
