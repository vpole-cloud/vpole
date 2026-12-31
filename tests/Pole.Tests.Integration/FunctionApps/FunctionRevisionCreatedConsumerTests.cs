// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using Microsoft.Extensions.Options;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Functions.Application.Commands;
using k8s;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.Events.Abstractions;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Application.Runtime.Provisioning;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Events;
using Pole.Features.Functions.Runtime.Activation;
using Pole.Features.Functions.Runtime.Agent;
using Pole.Features.Functions.Runtime.Consumers;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Provisioning;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceDeployments.Events;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Functions.Protocol;
using Pole.Testing.Kubernetes;
using Pole.Tests.Integration.ComputeProfiles;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;
using static Pole.Tests.Integration.FunctionApps.FunctionDeploymentStates;

namespace Pole.Tests.Integration.FunctionApps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class FunctionRevisionCreatedConsumerTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.ActAs(Data.User);
    }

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
            new CreateFunctionApp(
                Data.TenantId,
                "revoked-functions",
                $"revoked-functions-{Data.TenantId}",
                group.Name,
                RevisionRequest(),
                []))).RequireCreated();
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
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new NetworkPolicyWaitOptions()));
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
            Services.GetRequiredService<RecordFunctionRevisionStartFailure>(),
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
        // The target can get its enforcement back, so the revision waits instead of failing.
        await AssertWaitingAsync(created, checks: 1);
    }

    [Fact]
    public async Task Failed_kubernetes_apply_marks_revision_failed_and_redelivery_is_a_noop()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(
            new CreateFunctionApp(
                Data.TenantId,
                "consumer-functions",
                $"consumer-functions-{Data.TenantId}",
                group.Name,
                RevisionRequest(),
                []))).RequireCreated();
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
            Services.GetRequiredService<RecordFunctionRevisionStartFailure>(),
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
            new CreateFunctionApp(
                Data.TenantId,
                "unconfigured-runtime-functions",
                $"unconfigured-runtime-functions-{Data.TenantId}",
                group.Name,
                RevisionRequest(),
                []))).RequireCreated();
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var consumer = new FunctionRevisionCreatedConsumer(
            new MongoLoadFunctionRevisionProvisioningSubject(DbContext.FunctionApps, DbContext.FunctionRevisions)
                .InvokeAsync,
            Services.GetRequiredService<LoadFunctionAppById>(),
            Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>(),
            new FixedPlacementResolver(),
            manager,
            Services.GetRequiredService<FailFunctionRevision>(),
            Services.GetRequiredService<RecordFunctionRevisionStartFailure>(),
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
            new CreateFunctionApp(
                Data.TenantId,
                "ready-redelivery-functions",
                $"ready-redelivery-functions-{Data.TenantId}",
                group.Name,
                RevisionRequest(),
                []))).RequireCreated();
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
            Services.GetRequiredService<RecordFunctionRevisionStartFailure>(),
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
    public async Task Ready_revision_without_runtime_authentication_fails_and_is_stopped()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(
            new CreateFunctionApp(
                Data.TenantId,
                "ready-unconfigured-functions",
                $"ready-unconfigured-functions-{Data.TenantId}",
                group.Name,
                RevisionRequest(),
                []))).RequireCreated();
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
            Services.GetRequiredService<RecordFunctionRevisionStartFailure>(),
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
            new CreateFunctionApp(
                Data.TenantId,
                "restored-gateway-functions",
                $"restored-gateway-functions-{Data.TenantId}",
                group.Name,
                RevisionRequest(),
                []))).RequireCreated();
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
            Services.GetRequiredService<RecordFunctionRevisionStartFailure>(),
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
            new CreateFunctionApp(
                Data.TenantId,
                "stale-gateway-functions",
                $"stale-gateway-functions-{Data.TenantId}",
                group.Name,
                RevisionRequest(),
                []))).RequireCreated();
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
            Services.GetRequiredService<RecordFunctionRevisionStartFailure>(),
            [new RecordingProvisioner()],
            NullLogger<FunctionRevisionCreatedConsumer>.Instance);

        await consumer.HandleAppliedAsync(
            AppliedEvent(created) with { Generation = created.Placement.DesiredGeneration - 1 });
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
            markReady,
            promote,
            NullLogger<FunctionRevisionProvisioner>.Instance);

        await Consumer(manager, provisioner).HandleAsync(CreatedEvent(created));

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
        await UpdateAsync(created);
    }

    [Fact]
    public async Task Only_the_current_permanent_apply_failure_fails_the_waiting_revision()
    {
        var created = await CreateAsync("still-waiting");
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var consumer = StartingConsumer(manager);
        await ChangeDeploymentAsync(created, deployment => Failed(deployment, retryable: true));

        await consumer.HandleFailedAsync(FailedEvent(created, retryable: true));
        await consumer.HandleFailedAsync(
            FailedEvent(created, retryable: false) with { Generation = created.Placement.DesiredGeneration - 1 });
        await consumer.HandleFailedAsync(FailedEvent(created, retryable: false) with { Operation = "Delete" });
        await consumer.HandleFailedAsync(
            FailedEvent(created, retryable: false) with { EventCore = EventCore.Create("other-tenant") });

        Assert.IsType<ProvisioningFunctionRevisionStatus>((await RevisionAsync(created)).Status);

        await ChangeDeploymentAsync(created, deployment => Applied(deployment.Retry(DateTime.UtcNow)));
        await consumer.HandleAppliedAsync(AppliedEvent(created));

        Assert.IsType<ActiveFunctionRevisionStatus>((await RevisionAsync(created)).Status);
    }

    [Theory]
    [InlineData("503", "Unable to apply the Function revision: Kubernetes answered HTTP 503.")]
    [InlineData("429", "Unable to apply the Function revision: Kubernetes answered HTTP 429.")]
    [InlineData("409", "Unable to apply the Function revision: Kubernetes answered HTTP 409.")]
    [InlineData("disconnect", "Unable to apply the Function revision: the connection to Kubernetes failed.")]
    [InlineData("baseline-timeout", "Unable to check the network baseline: Kubernetes did not answer in time.")]
    public async Task Temporary_Kubernetes_error_delays_the_revision_until_the_next_applied_event(
        string failure,
        string reason)
    {
        var created = await CreateAsync("temporary-error");
        await ChangeDeploymentAsync(created, Applied);
        var api = await KubernetesApiAsync(created);
        var baselineFails = failure == "baseline-timeout";
        if (failure == "disconnect")
            api.Disconnect(CreatesDeployment, times: 1);
        else if (!baselineFails)
        {
            // A conflict is temporary only after the replacement of the existing object failed as well.
            if (failure == "409")
                api.Fail(CreatesDeployment, HttpStatusCode.Conflict);
            api.Fail(
                request => failure == "409"
                    ? request.Method == "GET" && request.Path.Contains("/deployments/", StringComparison.Ordinal)
                    : CreatesDeployment(request),
                (HttpStatusCode)int.Parse(failure),
                message: "secret-value");
        }

        using var client = api.CreateClient();
        var consumer = StartingConsumer(
            KubernetesManager(
                client,
                () => baselineFails
                    ? throw new TaskCanceledException("private-host timed out")
                    : new RuntimeCellIngressBaselineReady()));

        await consumer.HandleAsync(CreatedEvent(created));

        var waiting = await AssertWaitingAsync(created, checks: 1);
        Assert.Equal(new FunctionRevisionFailure("kubernetes-apply", reason, Reason: null), waiting.LastFailure);
        Assert.Equal(created.RevisionId, (await AppAsync(created)).PendingRevisionId);

        baselineFails = false;
        await consumer.HandleAppliedAsync(AppliedEvent(created));

        Assert.IsType<ActiveFunctionRevisionStatus>((await RevisionAsync(created)).Status);
        Assert.Equal(FunctionAppStatus.Ready, (await AppAsync(created)).Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task Object_that_Kubernetes_rejects_fails_the_revision_at_once(HttpStatusCode status)
    {
        var created = await CreateAsync("rejected-object");
        await ChangeDeploymentAsync(created, Applied);
        var api = await KubernetesApiAsync(created);
        api.Fail(CreatesDeployment, status, message: "secret-value");
        using var client = api.CreateClient();

        await StartingConsumer(KubernetesManager(client, () => new RuntimeCellIngressBaselineReady()))
            .HandleAsync(CreatedEvent(created));

        await AssertFailedAsync(created, "kubernetes-apply");
        Assert.Equal(
            $"Unable to apply the Function revision: Kubernetes rejected the request with HTTP {(int)status}.",
            Assert.IsType<FailedFunctionRevisionStatus>((await RevisionAsync(created)).Status).Failure.Message);
    }

    [Fact]
    public async Task Third_failed_check_in_a_row_fails_the_revision_and_frees_the_app()
    {
        var created = await CreateAsync("never-recovers");
        await ChangeDeploymentAsync(created, Applied);
        var manager = new RecordingKubernetesManager(Unavailable());
        var consumer = StartingConsumer(manager);

        // Both events of one start fail, and still count as one check.
        await consumer.HandleAsync(CreatedEvent(created));
        await consumer.HandleAppliedAsync(AppliedEvent(created));
        await AssertWaitingAsync(created, checks: 1);

        await PassTimeUntilNextCheckAsync(created.RevisionId);
        await consumer.HandleAppliedAsync(AppliedEvent(created));
        await AssertWaitingAsync(created, checks: 2);
        Assert.Empty(manager.BootstrapScaleRequests);

        await PassTimeUntilNextCheckAsync(created.RevisionId);
        await consumer.HandleAppliedAsync(AppliedEvent(created));

        await AssertFailedAsync(created, "start-retries-exhausted");
        Assert.Equal(
            "The revision could not start in 3 checks in a row. Last error: Kubernetes answered HTTP 503.",
            Assert.IsType<FailedFunctionRevisionStatus>((await RevisionAsync(created)).Status).Failure.Message);
        Assert.Equal([0], manager.BootstrapScaleRequests);
        Assert.Equal(
            1L,
            await DbContext.CountOutboxMessagesAsync(Data.TenantId, "pole.functions/v1/function-revision-failed"));
        await UpdateAsync(created);
    }

    [Fact]
    public async Task Active_revision_keeps_serving_while_an_update_cannot_start()
    {
        var created = await CreateAsync("update-waits");
        await ChangeDeploymentAsync(created, Applied);
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var consumer = StartingConsumer(manager);
        await consumer.HandleAppliedAsync(AppliedEvent(created));
        var serving = await AppAsync(created);
        var route = await RouteAsync(created);
        Assert.Equal(created.RevisionId, serving.ActiveRevisionId);

        await UpdateAsync(created);
        var updated = await AppAsync(created);
        var pendingId = Assert.IsType<string>(updated.PendingRevisionId);
        var deployment = await DbContext.ResourceDeployments
            .Find(item => item.Id == created.Placement.DeploymentId)
            .SingleAsync();
        await ChangeDeploymentAsync(created, Applied);
        var applied = AppliedEvent(created) with { Generation = deployment.DesiredGeneration };
        manager.ApplyResult = Unavailable();

        for (var check = 1; check <= FunctionRevision.StartChecks; check++)
        {
            await consumer.HandleAppliedAsync(applied);

            var app = await AppAsync(created);
            Assert.Equal(created.RevisionId, app.ActiveRevisionId);
            Assert.Equivalent(route, await RouteAsync(created), strict: true);
            Assert.IsType<ActiveFunctionRevisionStatus>((await RevisionAsync(created)).Status);
            if (check < FunctionRevision.StartChecks)
            {
                Assert.Equal(pendingId, app.PendingRevisionId);
                Assert.Equal(updated.AdmittedQuota, app.AdmittedQuota);
                await PassTimeUntilNextCheckAsync(pendingId);
            }
        }

        var free = await AppAsync(created);
        Assert.Null(free.PendingRevisionId);
        Assert.Equal(FunctionAppStatus.Ready, free.Status);
        Assert.Equal(serving.AdmittedQuota, free.AdmittedQuota);
        await UpdateAsync(created);
    }

    [Fact]
    public async Task Changed_compute_profile_reaches_the_pods_of_the_new_revision()
    {
        var profile = ComputeProfileTestData.CreateProfile(
            TestData.DefaultDeploymentTargetId,
            resourceTypes: [FunctionResourceDeployment.ResourceType],
            technicalName: "gpu");
        await Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles").InsertOneAsync(profile);
        var created = await CreateAsync("moves-to-gpu");
        await ChangeDeploymentAsync(created, Applied);
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var consumer = StartingConsumer(manager);
        await consumer.HandleAppliedAsync(AppliedEvent(created));

        (await Mediator.Send(Data.Change("moves-to-gpu", RevisionRequest()) with { ComputeProfile = "gpu" }))
            .RequireSuccess();
        var deployment = await DbContext.ResourceDeployments
            .Find(item => item.Id == created.Placement.DeploymentId)
            .SingleAsync();
        await ChangeDeploymentAsync(created, Applied);
        await consumer.HandleAppliedAsync(AppliedEvent(created) with { Generation = deployment.DesiredGeneration });

        Assert.Equal([1, 2], manager.Applied.Select(revision => revision.Revision.RevisionNumber));
        var before = manager.Applied[0].ToDeployment().Spec.Template.Spec;
        var after = manager.Applied[1].ToDeployment().Spec.Template.Spec;
        Assert.Null(before.RuntimeClassName);
        Assert.Equal("runc", after.RuntimeClassName);
        Assert.Equal("amd64", after.NodeSelector["kubernetes.io/arch"]);
        Assert.Equal("linux", after.NodeSelector["kubernetes.io/os"]);
        Assert.NotNull(after.Affinity.NodeAffinity);
        Assert.Equal("workload", Assert.Single(after.Tolerations).Key);
        var (old, current) = (before.Containers[0].Resources.Requests, after.Containers[0].Resources.Requests);
        Assert.Equal("1", current["nvidia.com/gpu"].ToString());
        Assert.Equal(old["cpu"], current["cpu"]);
        Assert.Equal(old["memory"], current["memory"]);
    }

    [Fact]
    public async Task Late_handler_never_fails_or_stops_a_revision_that_became_active()
    {
        var created = await CreateAsync("late-failure");
        await ChangeDeploymentAsync(created, Applied);
        await StoreFailedChecksAsync(created.RevisionId, FunctionRevision.StartChecks - 1);
        var other = StartingConsumer(new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted()));
        var manager = new RecordingKubernetesManager(Unavailable())
        {
            // Another handler starts the revision while the apply of this one hangs and then fails.
            OnApply = () => other.HandleAsync(CreatedEvent(created)),
        };

        await StartingConsumer(manager).HandleAppliedAsync(AppliedEvent(created));

        Assert.IsType<ActiveFunctionRevisionStatus>((await RevisionAsync(created)).Status);
        var app = await AppAsync(created);
        Assert.Equal(created.RevisionId, app.ActiveRevisionId);
        Assert.Equal(FunctionAppStatus.Ready, app.Status);
        Assert.Empty(manager.BootstrapScaleRequests);
        Assert.Equal(
            0L,
            await DbContext.CountOutboxMessagesAsync(Data.TenantId, "pole.functions/v1/function-revision-failed"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(FunctionRevision.StartChecks - 1)]
    public async Task Parallel_handlers_count_one_failed_check(int storedChecks)
    {
        var created = await CreateAsync("parallel-failures");
        await ChangeDeploymentAsync(created, Applied);
        if (storedChecks > 0)
            await StoreFailedChecksAsync(created.RevisionId, storedChecks);
        var arrived = 0;
        var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new RecordingKubernetesManager(Unavailable())
        {
            OnApply = async () =>
            {
                if (Interlocked.Increment(ref arrived) == 2)
                    allArrived.SetResult();
                await allArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            },
        };
        var consumer = StartingConsumer(manager);

        await Task.WhenAll(
            consumer.HandleAsync(CreatedEvent(created)),
            consumer.HandleAppliedAsync(AppliedEvent(created)));

        if (storedChecks == 0)
        {
            await AssertWaitingAsync(created, checks: 1);
            return;
        }

        await AssertFailedAsync(created, "start-retries-exhausted");
        // The handler that lost the race also stops the failed revision, because it may have scaled it up itself.
        Assert.All(manager.BootstrapScaleRequests, replicas => Assert.Equal(0, replicas));
        Assert.NotEmpty(manager.BootstrapScaleRequests);
        Assert.Equal(
            1L,
            await DbContext.CountOutboxMessagesAsync(Data.TenantId, "pole.functions/v1/function-revision-failed"));
    }

    [Fact]
    public async Task Failure_of_an_outdated_check_is_not_counted()
    {
        var created = await CreateAsync("outdated-check");
        var read = await RevisionAsync(created);
        await StoreFailedChecksAsync(created.RevisionId, FunctionRevision.StartChecks - 1);

        var outcome = await Services.GetRequiredService<RecordFunctionRevisionStartFailure>()(
            read,
            new FunctionRevisionFailure("kubernetes-apply", "Kubernetes answered HTTP 503.", Reason: null));

        Assert.IsType<FunctionRevisionStartSuperseded>(outcome.Value);
        await AssertWaitingAsync(created, FunctionRevision.StartChecks - 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Final_error_stops_the_revision_only_after_the_failure_is_stored(bool alreadyReady)
    {
        var created = await CreateStartingAtOneAsync("final-error");
        if (alreadyReady)
            await MarkReadyAsync(created);
        FunctionRevisionStatus? statusWhenScaled = null;
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted())
        {
            OnScale = async () => statusWhenScaled = (await RevisionAsync(created)).Status,
        };
        // Without a free route the promotion of a ready revision fails.
        if (alreadyReady)
            await DbContext.FunctionRouteBindings.DeleteOneAsync(item => item.FunctionAppId == created.FunctionAppId);

        await Consumer(manager, AgentProvisioner(manager, () => Task.CompletedTask, fails: true))
            .HandleAsync(CreatedEvent(created));

        await AssertFailedAsync(created, alreadyReady ? "promotion" : "agent-metadata");
        Assert.Equal([0], manager.BootstrapScaleRequests);
        Assert.IsType<FailedFunctionRevisionStatus>(statusWhenScaled);
    }

    [Fact]
    public async Task Reason_is_read_from_the_pods_before_the_failed_revision_is_stopped()
    {
        var created = await CreateAsync("missing-image");
        await ChangeDeploymentAsync(created, Applied);
        var running = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        await StartingConsumer(running).HandleAppliedAsync(AppliedEvent(created));
        var route = await RouteAsync(created);
        await UpdateAsync(created, RevisionRequest() with { Scaling = new FunctionScalingPolicy(0, 5, 4, 8, 60, 1) });
        var pendingId = Assert.IsType<string>((await AppAsync(created)).PendingRevisionId);
        var deployment = await DbContext.ResourceDeployments
            .Find(item => item.Id == created.Placement.DeploymentId)
            .SingleAsync();
        await ChangeDeploymentAsync(created, Applied);
        var steps = new List<string>();
        var coordinator = new FakeCluster();
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted())
        {
            Cluster = new FakeCluster(),
            OnReadStartProblem = () =>
            {
                steps.Add("reason");
                return "ImagePullBackOff";
            },
            OnScale = () =>
            {
                steps.Add("stop");
                return Task.CompletedTask;
            },
        };

        // The coordinator has no endpoints, so no instance ever becomes ready.
        await Consumer(manager, AgentProvisioner(manager, () => Task.CompletedTask, fails: false, coordinator))
            .HandleAppliedAsync(AppliedEvent(created) with { Generation = deployment.DesiredGeneration });

        Assert.Equal(["reason", "stop"], steps);
        var revision = await DbContext.FunctionRevisions.Find(item => item.Id == pendingId).SingleAsync();
        Assert.Equal(
            new FunctionRevisionFailure(
                "activation",
                "Function revision did not become ready before the activation deadline (1 seconds).",
                "ImagePullBackOff"),
            Assert.IsType<FailedFunctionRevisionStatus>(revision.Status).Failure);
        var app = await AppAsync(created);
        Assert.Equal((FunctionAppStatus.Ready, created.RevisionId), (app.Status, app.ActiveRevisionId));
        Assert.IsType<ActiveFunctionRevisionStatus>((await RevisionAsync(created)).Status);
        Assert.Equivalent(route, await RouteAsync(created), strict: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_final_error_leaves_a_revision_that_another_handler_started(bool onlyReady)
    {
        var created = await CreateStartingAtOneAsync("late-final-error");
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var other = Consumer(manager, AgentProvisioner(manager, () => Task.CompletedTask, fails: false));
        var late = Consumer(
            manager,
            AgentProvisioner(
                manager,
                async () =>
                {
                    if (onlyReady)
                        await MarkReadyAsync(created);
                    else
                        await other.HandleAppliedAsync(AppliedEvent(created));
                    throw new HttpRequestException("The connection was reset.");
                },
                fails: true));

        await late.HandleAsync(CreatedEvent(created));

        Assert.DoesNotContain(0, manager.BootstrapScaleRequests);
        if (onlyReady)
        {
            Assert.IsType<ReadyFunctionRevisionStatus>((await RevisionAsync(created)).Status);
            // The next event continues at the promotion.
            await other.HandleAppliedAsync(AppliedEvent(created));
        }

        Assert.IsType<ActiveFunctionRevisionStatus>((await RevisionAsync(created)).Status);
        Assert.Equal(FunctionAppStatus.Ready, (await AppAsync(created)).Status);
        Assert.Equal(
            0L,
            await DbContext.CountOutboxMessagesAsync(Data.TenantId, "pole.functions/v1/function-revision-failed"));
    }

    [Fact]
    public async Task Handler_without_runtime_authentication_leaves_a_revision_that_another_handler_promoted()
    {
        var created = await CreateStartingAtOneAsync("late-unconfigured");
        await MarkReadyAsync(created);
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var other = StartingConsumer(manager);
        var loadPlacement = Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>();
        var late = Consumer(
            manager,
            provisioner: null,
            new FunctionResourcePlacementResolver(async (request, ct) =>
            {
                await other.HandleAppliedAsync(AppliedEvent(created), ct);
                return await loadPlacement(request, cancellationToken: ct);
            }));

        await late.HandleAsync(CreatedEvent(created));

        Assert.IsType<ActiveFunctionRevisionStatus>((await RevisionAsync(created)).Status);
        Assert.Empty(manager.BootstrapScaleRequests);
    }

    [Fact]
    public async Task Late_success_does_not_change_the_scale_of_an_active_revision()
    {
        var created = await CreateAsync("late-success");
        await ChangeDeploymentAsync(created, Applied);
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var other = Consumer(manager, AgentProvisioner(manager, () => Task.CompletedTask, fails: false));
        var late = Consumer(
            manager,
            AgentProvisioner(manager, () => other.HandleAppliedAsync(AppliedEvent(created)), fails: false));

        await late.HandleAsync(CreatedEvent(created));

        Assert.IsType<ActiveFunctionRevisionStatus>((await RevisionAsync(created)).Status);
        Assert.Empty(manager.BootstrapScaleRequests);
    }

    [Fact]
    public async Task Late_activation_of_an_idle_active_revision_only_starts_one_needless_pod()
    {
        var created = await CreateAsync("late-activation");
        await ChangeDeploymentAsync(created, Applied);
        var cluster = new FakeCluster();
        var otherManager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted())
        {
            Cluster = cluster,
        };
        var other = Consumer(
            otherManager,
            AgentProvisioner(otherManager, () => Task.CompletedTask, fails: false, cluster));
        StoredStart? stored = null;
        var lateManager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted())
        {
            Cluster = cluster,
            OnApply = async () =>
            {
                await other.HandleAppliedAsync(AppliedEvent(created));
                // The scaler does this after the idle delay.
                cluster.Scale(0);
                stored = await StoredAsync();
            },
        };
        var late = Consumer(
            lateManager,
            AgentProvisioner(lateManager, () => Task.CompletedTask, fails: false, cluster));

        await late.HandleAsync(CreatedEvent(created));

        // The last start is the needless one. The scaler stops it again after the idle delay.
        Assert.Equal([1, 0, 1], cluster.Scales);
        Assert.Empty(lateManager.BootstrapScaleRequests);
        Assert.IsType<ActiveFunctionRevisionStatus>(stored?.Revision.Status);
        Assert.Equivalent(stored, await StoredAsync(), strict: true);
        Assert.Equal(
            1L,
            await DbContext.CountOutboxMessagesAsync(Data.TenantId, "pole.functions/v1/function-revision-promoted"));
        Assert.Equal(
            0L,
            await DbContext.CountOutboxMessagesAsync(Data.TenantId, "pole.functions/v1/function-revision-failed"));

        async Task<StoredStart> StoredAsync() => new(
            await RevisionAsync(created),
            await AppAsync(created),
            await RouteAsync(created));
    }

    [Fact]
    public async Task Revision_that_a_handler_scales_up_after_its_failure_returns_to_zero()
    {
        var created = await CreateStartingAtOneAsync("failed-first");
        var cluster = new FakeCluster();
        var failingManager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted())
        {
            Cluster = cluster,
        };
        var failing = Consumer(
            failingManager,
            AgentProvisioner(failingManager, () => Task.CompletedTask, fails: true, cluster));
        var startingManager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted())
        {
            Cluster = cluster,
            OnApply = () => failing.HandleAppliedAsync(AppliedEvent(created)),
        };
        var starting = Consumer(
            startingManager,
            AgentProvisioner(startingManager, () => Task.CompletedTask, fails: false, cluster));

        await starting.HandleAsync(CreatedEvent(created));

        await AssertFailedAsync(created, "agent-metadata");
        Assert.Equal([1, 0, 1, 0], cluster.Scales);
    }

    [Theory]
    [InlineData("deleting")]
    [InlineData("app deleted")]
    [InlineData("revision deleted")]
    public async Task Late_final_error_never_scales_a_revision_of_a_deleted_app(string state)
    {
        var created = await CreateStartingAtOneAsync("late-deleted");
        var manager = new RecordingKubernetesManager(new FunctionRevisionKubernetesMutationCompleted());
        var provisioner = AgentProvisioner(
            manager,
            () => state switch
            {
                "deleting" => DbContext.FunctionApps.UpdateOneAsync(
                    item => item.Id == created.FunctionAppId,
                    Builders<FunctionApp>.Update.Set(item => item.DesiredState, FunctionAppDesiredState.Deleting)),
                "app deleted" => DbContext.FunctionApps.DeleteOneAsync(item => item.Id == created.FunctionAppId),
                _ => DbContext.FunctionRevisions.DeleteOneAsync(item => item.Id == created.RevisionId),
            },
            fails: true);

        await Consumer(manager, provisioner).HandleAsync(CreatedEvent(created));

        Assert.Empty(manager.BootstrapScaleRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_revision_that_could_not_be_stopped_is_removed_by_the_next_cleanup(bool unexpectedError)
    {
        var created = await CreateStartingAtOneAsync("failed-stop");
        var api = await KubernetesApiAsync(created);
        using var client = api.CreateClient();
        var manager = KubernetesManager(client, () => new RuntimeCellIngressBaselineReady());
        var app = await AppAsync(created);
        var placement = Assert.IsType<FunctionResourcePlacement>(
            (await new FunctionResourcePlacementResolver(
                Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>()).ResolveForStartAsync(app))
            .Value);
        var name = new FunctionRevisionInKubernetes(app, await RevisionAsync(created), placement).DeploymentName;
        var provisioner = AgentProvisioner(
            manager,
            () =>
            {
                api.Modify<V1Deployment>(placement.KubernetesNamespace, name, item => item.Spec.Replicas = 1);
                if (!unexpectedError)
                    api.Fail(
                        request => request.Method == "PUT" && request.Path.EndsWith("/scale", StringComparison.Ordinal),
                        HttpStatusCode.ServiceUnavailable);
                return Task.CompletedTask;
            },
            fails: true);

        await Consumer(unexpectedError ? new ThrowingScaleManager(manager) : manager, provisioner)
            .HandleAsync(CreatedEvent(created));

        await AssertFailedAsync(created, "agent-metadata");
        Assert.Equal(1, api.Get<V1Deployment>(placement.KubernetesNamespace, name)!.Spec.Replicas);

        // The deployment runs this at each apply and at each periodic verification.
        await new FunctionFinishedRevisionCleanup(
            Services.GetRequiredService<LoadFunctionAppRevisions>(),
            new FixedKubernetesClientProvider(client),
            NullLogger<FunctionFinishedRevisionCleanup>.Instance).RunAsync(
            await AppAsync(created),
            placement,
            CancellationToken.None);

        Assert.Null(api.Get<V1Deployment>(placement.KubernetesNamespace, name));
    }

    private static FunctionRevisionKubernetesOperationError Unavailable() => new(
        new FunctionRevisionKubernetesUnavailable("Kubernetes answered HTTP 503."));

    private static bool CreatesDeployment(FakeKubernetesRequest request) => request.Method == "POST" &&
        request.Path.EndsWith("/deployments", StringComparison.Ordinal);

    private async Task<FakeKubernetesApi> KubernetesApiAsync(CreateFunctionAppResponse created)
    {
        var cell = await DbContext.RuntimeCells.Find(item => item.Id == created.Placement.RuntimeCellId).SingleAsync();
        return new FakeKubernetesApi().AddNamespace(cell.KubernetesNamespace);
    }

    /// <summary>The real manager on a target that may run workloads.</summary>
    private static FunctionRevisionKubernetesManager KubernetesManager(
        IKubernetes client,
        Func<EnsureRuntimeCellIngressBaselineOutcome> baseline)
    {
        var target = DeploymentTargetNetworkPolicyTests.Target().ToLookupDto();
        return new FunctionRevisionKubernetesManager(
            new FixedKubernetesClientProvider(client),
            (id, _) => Task.FromResult(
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
                    })),
            (_, _) => Task.FromResult(baseline()),
            [],
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new NetworkPolicyWaitOptions()));
    }

    private async Task<FunctionRevisionStartFailures> AssertWaitingAsync(CreateFunctionAppResponse created, int checks)
    {
        var status = Assert.IsType<ProvisioningFunctionRevisionStatus>((await RevisionAsync(created)).Status);
        var failures = Assert.IsType<FunctionRevisionStartFailures>(status.StartFailures);
        Assert.Equal(checks, failures.Count);
        return failures;
    }

    private Task StoreFailedChecksAsync(string revisionId, int checks) => SetStartFailuresAsync(
        revisionId,
        new FunctionRevisionStartFailures(
            checks,
            DateTimeOffset.UtcNow.AddMinutes(-5),
            new FunctionRevisionFailure("kubernetes-apply", "Kubernetes answered HTTP 503.", Reason: null)));

    /// <summary>Moves the last failure back instead of waiting for the next periodic verification.</summary>
    private async Task PassTimeUntilNextCheckAsync(string revisionId)
    {
        var revision = await DbContext.FunctionRevisions.Find(item => item.Id == revisionId).SingleAsync();
        var failures = Assert.IsType<ProvisioningFunctionRevisionStatus>(revision.Status).StartFailures!;
        await SetStartFailuresAsync(
            revisionId,
            failures with { LastFailedAtUtc = failures.LastFailedAtUtc.AddMinutes(-5) });
    }

    private async Task SetStartFailuresAsync(string revisionId, FunctionRevisionStartFailures failures) =>
        await DbContext.FunctionRevisions.UpdateOneAsync(
            item => item.Id == revisionId,
            Builders<FunctionRevision>.Update.Set(
                item => item.Status,
                new ProvisioningFunctionRevisionStatus { StartFailures = failures }));

    private Task<FunctionRouteBinding> RouteAsync(CreateFunctionAppResponse created) => DbContext.FunctionRouteBindings
        .Find(item => item.FunctionAppId == created.FunctionAppId)
        .SingleAsync();

    private async Task UpdateAsync(CreateFunctionAppResponse created, FunctionAppSpec? spec = null) =>
        (await Mediator.Send(Data.Change((await AppAsync(created)).Name, spec ?? RevisionRequest(), ["changed"])))
        .RequireSuccess();

    private async Task<CreateFunctionAppResponse> CreateAsync(string name, FunctionAppSpec? spec = null)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        return (await Mediator.Send(
            new CreateFunctionApp(
                Data.TenantId,
                name,
                $"{name}-{Data.TenantId}",
                group.Name,
                spec ?? RevisionRequest(),
                []))).RequireCreated();
    }

    /// <summary>An app with an applied deployment, whose revision keeps at least one instance.</summary>
    private async Task<CreateFunctionAppResponse> CreateStartingAtOneAsync(string name)
    {
        var created = await CreateAsync(
            name,
            RevisionRequest() with { Scaling = new FunctionScalingPolicy(1, 5, 4, 8, 60, 30) });
        await ChangeDeploymentAsync(created, Applied);
        return created;
    }

    private async Task MarkReadyAsync(CreateFunctionAppResponse created) =>
        (await Services.GetRequiredService<MarkFunctionRevisionReady>()(
            Data.TenantId,
            created.FunctionAppId,
            created.RevisionId)).RequireLifecycleSuccess();

    /// <summary>
    ///     The real provisioner. <paramref name="beforeAnswer" /> runs while it waits for the Agent, so a test can put the
    ///     whole work of another handler there. With a <paramref name="cluster" /> the activation is real as well.
    /// </summary>
    private FunctionRevisionProvisioner AgentProvisioner(
        IFunctionRevisionKubernetesManager manager,
        Func<Task> beforeAnswer,
        bool fails,
        FakeCluster? cluster = null) => new(
        cluster is null
            ? new SingleEndpointActivator()
            : new FunctionRevisionActivator(cluster, cluster, manager, TimeProvider.System),
        new OvertakenAgentClient(beforeAnswer, fails),
        Services.GetRequiredService<MarkFunctionRevisionReady>(),
        Services.GetRequiredService<PromoteFunctionRevision>(),
        NullLogger<FunctionRevisionProvisioner>.Instance);

    /// <summary>A consumer that reads the stored deployment, with a provisioner that promotes the revision.</summary>
    private FunctionRevisionCreatedConsumer StartingConsumer(IFunctionRevisionKubernetesManager manager) => Consumer(
        manager,
        new CompletingProvisioner(
            Services.GetRequiredService<MarkFunctionRevisionReady>(),
            Services.GetRequiredService<PromoteFunctionRevision>()));

    private FunctionRevisionCreatedConsumer Consumer(
        IFunctionRevisionKubernetesManager manager,
        IFunctionRevisionProvisioner? provisioner,
        IFunctionResourcePlacementResolver? placementResolver = null)
    {
        var loadPlacement = Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>();
        return new FunctionRevisionCreatedConsumer(
            new MongoLoadFunctionRevisionProvisioningSubject(DbContext.FunctionApps, DbContext.FunctionRevisions)
                .InvokeAsync,
            Services.GetRequiredService<LoadFunctionAppById>(),
            loadPlacement,
            placementResolver ?? new FunctionResourcePlacementResolver(loadPlacement),
            manager,
            Services.GetRequiredService<FailFunctionRevision>(),
            Services.GetRequiredService<RecordFunctionRevisionStartFailure>(),
            provisioner is null ? [] : [provisioner],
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
        created.Placement.DesiredGeneration,
        "Apply",
        "TestFailure",
        retryable)
    {
        EventCore = EventCore.Create(Data.TenantId),
    };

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
                    created.Placement.DesiredGeneration,
                    created.Placement.DesiredGeneration,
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
        created.Placement.DesiredGeneration)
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

        public Task<FunctionResourcePlacementOutcome> ResolveForStopAsync(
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
                "507f1f77bcf86cd799439044",
                ResourceDeploymentTestData.ContractCompute(app.Placement.DeploymentTargetId)));
    }

    private sealed class RecordingKubernetesManager(
        FunctionRevisionKubernetesMutationOutcome applyResult
    ) : IFunctionRevisionKubernetesManager
    {
        public int ApplyCalls => Applied.Count;
        public List<FunctionRevisionInKubernetes> Applied { get; } = [];
        public FunctionRevisionKubernetesMutationOutcome ApplyResult { get; set; } = applyResult;
        public Func<Task>? OnApply { get; init; }
        public Func<Task>? OnScale { get; init; }
        public FakeCluster? Cluster { get; init; }
        public List<int> BootstrapScaleRequests { get; } = [];
        public Func<string>? OnReadStartProblem { get; init; }

        public async Task<FunctionRevisionKubernetesMutationOutcome> ApplyAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default)
        {
            Applied.Add(revision);
            if (OnApply is not null)
                await OnApply();
            return ApplyResult;
        }

        public Task<string?> ReadStartProblemAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => Task.FromResult(OnReadStartProblem?.Invoke());

        public Task<FunctionRevisionKubernetesMutationOutcome> UpdateNetworkPolicyWaitAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionRevisionKubernetesMutationOutcome> DeleteAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<FunctionRevisionKubernetesMutationOutcome>(
                new FunctionRevisionKubernetesMutationCompleted());

        public async Task<FunctionRevisionKubernetesMutationOutcome> ScaleProvisioningAsync(
            FunctionRevisionInKubernetes revision,
            int replicas,
            CancellationToken cancellationToken = default)
        {
            BootstrapScaleRequests.Add(replicas);
            Cluster?.Scale(replicas);
            if (OnScale is not null)
                await OnScale();
            return new FunctionRevisionKubernetesMutationCompleted();
        }

        public Task<FunctionRevisionKubernetesMutationOutcome> ScaleAsync(
            FunctionRevisionInKubernetes revision,
            int replicas,
            long coordinationGeneration,
            CancellationToken cancellationToken = default)
        {
            (Cluster ?? throw new NotSupportedException()).Scale(replicas);
            return Task.FromResult<FunctionRevisionKubernetesMutationOutcome>(
                new FunctionRevisionKubernetesMutationCompleted());
        }

        public Task<FunctionReplicaStateOutcome> ReadReplicaStateAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<FunctionReplicaStateOutcome>(new FunctionReplicaState(0, 0, 0));
    }

    /// <summary>Applies the revision, but every scale ends with an exception that is not a Kubernetes error.</summary>
    private sealed class ThrowingScaleManager(
        IFunctionRevisionKubernetesManager inner
    ) : IFunctionRevisionKubernetesManager
    {
        public Task<FunctionRevisionKubernetesMutationOutcome> ApplyAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => inner.ApplyAsync(revision, cancellationToken);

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
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("provider-bug");

        public Task<FunctionRevisionKubernetesMutationOutcome> ScaleAsync(
            FunctionRevisionInKubernetes revision,
            int replicas,
            long coordinationGeneration,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionReplicaStateOutcome> ReadReplicaStateAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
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

    /// <summary>The replicas of one revision, with a ready endpoint while there are any, and its activation leases.</summary>
    private sealed class FakeCluster : IFunctionEndpointRegistry, IFunctionActivationCoordinator
    {
        private long generation;

        public List<int> Scales { get; } = [];

        public void Scale(int replicas) => Scales.Add(replicas);

        public FunctionEndpointSnapshot GetSnapshot(FunctionServiceKey service) => new(
            service,
            Scales.LastOrDefault() > 0 ? [new FunctionEndpoint("10.0.0.1", 8080, "pod-1")] : [],
            DateTimeOffset.UtcNow);

        public Task<FunctionActivationBeginDecision> BeginActivationAsync(
            FunctionRevisionCoordinationKey key,
            FunctionActivationBeginRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(
            new FunctionActivationBeginDecision(
                FunctionActivationBeginDecisionKind.Granted,
                new FunctionActivationLease(
                    request.OperationId,
                    "activation-lease",
                    ++generation,
                    request.DesiredReplicas,
                    DateTimeOffset.MaxValue),
                FunctionActivationRejection.None,
                0));

        public Task<FunctionActivationCompleteDecision> CompleteActivationAsync(
            FunctionRevisionCoordinationKey key,
            FunctionActivationCompleteRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(FunctionActivationCompleteDecision.Completed);

        public void ReplaceTarget(string deploymentTargetId, IEnumerable<V1EndpointSlice> slices) =>
            throw new NotSupportedException();

        public void ApplySlice(string deploymentTargetId, V1EndpointSlice slice) => throw new NotSupportedException();

        public void DeleteSlice(
            string deploymentTargetId,
            string @namespace,
            string sliceName) => throw new NotSupportedException();

        public void RemoveTarget(string deploymentTargetId) => throw new NotSupportedException();
    }

    private sealed record StoredStart(
        FunctionRevision Revision,
        FunctionApp App,
        FunctionRouteBinding Route
    );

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
