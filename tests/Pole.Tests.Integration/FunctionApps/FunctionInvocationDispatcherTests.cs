// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Pole.Features.Functions.Application.Runtime.Timers;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Activation;
using Pole.Features.Functions.Runtime.Agent;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Gateway;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Timers;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Functions.Protocol;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

[Collection(IntegrationTestCollection.Global2)]
public sealed class FunctionInvocationDispatcherTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-07-18T12:10:30Z");
    private static readonly FunctionEndpoint FirstEndpoint = new("10.42.0.11", 8080, "pod-1");
    private static readonly FunctionEndpoint SecondEndpoint = new("10.42.0.12", 8080, "pod-2");

    [Fact]
    public async Task Successful_timer_dispatch_persists_running_before_succeeded_and_deterministic_meter_events()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject);
        await InsertAsync(subject, invocation);
        var observedRunning = false;
        var agent = new RecordingAgentClient
        {
            ObserveHandler = async (endpoint, attemptId) =>
            {
                var persisted = await DbContext.FunctionInvocations
                    .Find(candidate => candidate.Id == invocation.Id)
                    .SingleAsync();
                var startedMeter = await DbContext.FunctionMeterEvents
                    .Find(candidate => candidate.InvocationId == invocation.Id &&
                        candidate.Phase == FunctionMeterEventPhase.Started)
                    .SingleAsync();
                observedRunning = persisted.State == FunctionInvocationState.Running &&
                    startedMeter.Id == MeterId(invocation.Id, 1, FunctionMeterEventPhase.Started);
                return SuccessfulCompletion(endpoint, attemptId);
            },
        };

        var admission = new RecordingAdmissionCoordinator();
        await CreateDispatcher(agent, admission: admission).RunOnceAsync(CancellationToken.None);

        Assert.True(observedRunning);
        var persisted = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(FunctionInvocationState.Succeeded, persisted.State);
        Assert.Equal(Now.AddSeconds(2), persisted.CompletedAtUtc);
        Assert.Equal(Now.AddSeconds(2).AddDays(7).UtcDateTime, persisted.ExpiresAtUtc);
        Assert.Null(persisted.Lease);

        var meterEvents = await DbContext.FunctionMeterEvents
            .Find(candidate => candidate.InvocationId == invocation.Id)
            .SortBy(candidate => candidate.Phase)
            .ToListAsync();
        Assert.Collection(
            meterEvents,
            started =>
            {
                Assert.Equal(MeterId(invocation.Id, 1, FunctionMeterEventPhase.Started), started.Id);
                Assert.Equal(FunctionMeterEventPhase.Started, started.Phase);
                Assert.Null(started.Outcome);
                Assert.Null(started.ExecutionDurationMilliseconds);
                Assert.Equal(Now, started.OccurredAtUtc);
            },
            completed =>
            {
                Assert.Equal(MeterId(invocation.Id, 1, FunctionMeterEventPhase.Completed), completed.Id);
                Assert.Equal(FunctionMeterEventPhase.Completed, completed.Phase);
                Assert.Equal(FunctionMeterOutcome.Succeeded, completed.Outcome);
                Assert.Equal(2000, completed.ExecutionDurationMilliseconds);
                Assert.Equal(Now.AddSeconds(2), completed.OccurredAtUtc);
            });

        var payload = Assert.IsType<TimerFunctionInvocationPayload>(Assert.Single(agent.ExecuteRequests).Payload);
        Assert.Equal(subject.Trigger.TriggerId, payload.TriggerId);
        Assert.Equal(subject.Trigger.ScheduleVersion, payload.ScheduleVersion);
        Assert.Equal(invocation.Id, payload.OccurrenceId);
        Assert.Equal(invocation.ScheduledForUtc, payload.ScheduledForUtc);
        Assert.Equal(Now, payload.FiredAtUtc);
        Assert.Equal(invocation.IsPastDue, payload.IsPastDue);
        Assert.Equal(invocation.MissedOccurrenceCount, payload.MissedOccurrenceCount);
        var admissionRequest = Assert.Single(admission.AcquireRequests);
        Assert.Equal(invocation.Id, admissionRequest.Request.InvocationId);
        Assert.Equal(FunctionAdmissionTriggerKind.Timer, admissionRequest.Request.TriggerKind);
        Assert.Equal(0, admissionRequest.Request.ReservedBytes);
        Assert.Equal($"timer:{CreateAttemptId(invocation.Id, 1)}", admissionRequest.Request.AdmissionId);
        var release = Assert.Single(admission.ReleaseRequests);
        Assert.Equal(admissionRequest.Token.LeaseId, release.Request.LeaseId);
        Assert.Equal(admissionRequest.Token.CoordinatorIncarnation, release.Request.CoordinatorIncarnation);
    }

    [Fact]
    public async Task Retryable_agent_completion_schedules_retry_and_records_attempt_outcome()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject);
        await InsertAsync(subject, invocation);
        var agent = new RecordingAgentClient
        {
            ObserveHandler = (endpoint, attemptId) => Task.FromResult(
                new FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>(
                    HttpStatusCode.OK,
                    new FunctionAttemptStatusResponse(
                        endpoint.TargetUid!,
                        Now.AddSeconds(2),
                        new CompletedFunctionAttemptStatus(
                            attemptId,
                            Now,
                            Now.AddSeconds(2),
                            FunctionAttemptOutcome.RetryableFailure,
                            Result: null,
                            Failure: new FunctionAttemptFailure(
                                "dependency_busy",
                                "Try again.",
                                FunctionFailureOrigin.User))),
                    Error: null)),
        };

        await CreateDispatcher(agent).RunOnceAsync(CancellationToken.None);

        var persisted = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(FunctionInvocationState.RetryScheduled, persisted.State);
        Assert.Equal(1, persisted.AttemptNumber);
        Assert.Equal(Now.AddSeconds(7), persisted.NextAttemptAtUtc);
        Assert.Equal("dependency_busy", persisted.Error?.Code);
        Assert.True(persisted.Error?.Retryable is true);
        Assert.Null(persisted.Lease);

        var completed = await DbContext.FunctionMeterEvents
            .Find(candidate => candidate.InvocationId == invocation.Id &&
                candidate.Phase == FunctionMeterEventPhase.Completed)
            .SingleAsync();
        Assert.Equal(FunctionMeterOutcome.RetryableFailure, completed.Outcome);
        Assert.Equal(2000, completed.ExecutionDurationMilliseconds);
    }

    [Theory]
    [InlineData(FunctionInvocationState.Dispatching)]
    [InlineData(FunctionInvocationState.Running)]
    public async Task Expired_attempt_lease_is_recovered_without_calling_an_agent(FunctionInvocationState state)
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(1, []));
        var leased = invocation.AcquireDispatchLease(
            "abandoned-dispatcher",
            "expired-lease",
            Now.AddMinutes(-2),
            Now.AddMinutes(-1));
        if (state == FunctionInvocationState.Running)
            leased = leased.MarkRunning("expired-lease", Now.AddSeconds(-90));
        await InsertAsync(subject, leased);
        var agent = new RecordingAgentClient();

        await CreateDispatcher(agent).RunOnceAsync(CancellationToken.None);

        var recovered = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(FunctionInvocationState.Failed, recovered.State);
        Assert.Equal("attempt_lease_expired", recovered.Error?.Code);
        Assert.True(recovered.Error?.Retryable is true);
        Assert.Equal(Now, recovered.CompletedAtUtc);
        Assert.Null(recovered.Lease);
        Assert.Empty(agent.ReservedEndpoints);
        Assert.Empty(agent.ExecutedEndpoints);
        var meters = await DbContext.FunctionMeterEvents
            .Find(candidate => candidate.InvocationId == invocation.Id)
            .ToListAsync();
        if (state == FunctionInvocationState.Running)
        {
            var completed = Assert.Single(meters);
            Assert.Equal(FunctionMeterEventPhase.Completed, completed.Phase);
            Assert.Equal(FunctionMeterOutcome.PlatformFailure, completed.Outcome);
        }
        else
        {
            Assert.Empty(meters);
        }
    }

    [Fact]
    public async Task Cross_tenant_app_and_revision_references_fail_permanently()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject, tenantId: "tenant-2");
        await InsertAsync(subject, invocation);
        var agent = new RecordingAgentClient();

        await CreateDispatcher(agent).RunOnceAsync(CancellationToken.None);

        var failed = await DbContext.FunctionInvocations.Find(candidate => candidate.Id == invocation.Id).SingleAsync();
        Assert.Equal(FunctionInvocationState.Failed, failed.State);
        Assert.Equal("revision_unavailable", failed.Error?.Code);
        Assert.Equal(Now.AddDays(7).UtcDateTime, failed.ExpiresAtUtc);
        Assert.False(failed.Error?.Retryable is true);
        Assert.Empty(agent.ReservedEndpoints);
        Assert.Empty(agent.ExecutedEndpoints);
        Assert.Equal(
            0,
            await DbContext.FunctionMeterEvents.CountDocumentsAsync(candidate =>
                candidate.InvocationId == invocation.Id));
    }

    [Fact]
    public async Task Ambiguous_execute_is_reconciled_only_on_the_same_agent_and_never_rerouted()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject);
        await InsertAsync(subject, invocation);
        var agent = new RecordingAgentClient
        {
            ExecuteHandler = (
                _, _,
                _) => throw new HttpRequestException("Connection closed after upload."),
            ObserveHandler = (_, _) => throw new HttpRequestException("Agent remains unreachable."),
        };

        var admission = new RecordingAdmissionCoordinator();
        await CreateDispatcher(agent, [FirstEndpoint, SecondEndpoint], admission).RunOnceAsync(CancellationToken.None);

        Assert.Equal(new[] { FirstEndpoint }, agent.ReservedEndpoints);
        Assert.Equal(new[] { FirstEndpoint }, agent.ExecutedEndpoints);
        Assert.Equal(new[] { FirstEndpoint }, agent.ObservedEndpoints);
        var persisted = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(FunctionInvocationState.Dispatching, persisted.State);
        Assert.NotNull(persisted.Lease);
        Assert.Equal(
            0,
            await DbContext.FunctionMeterEvents.CountDocumentsAsync(candidate =>
                candidate.InvocationId == invocation.Id));
        Assert.Single(admission.ReleaseRequests);
    }

    [Fact]
    public async Task Admission_rejection_with_one_user_attempt_defers_without_consuming_attempt_budget()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(1, []));
        await InsertAsync(subject, invocation);
        var agent = new RecordingAgentClient();
        var admission = new RecordingAdmissionCoordinator
        {
            AcquireHandler = (_, _) => Task.FromResult(
                new FunctionAdmissionDecision(
                    FunctionAdmissionDecisionKind.Rejected,
                    null,
                    FunctionAdmissionRejection.RevisionQuiescing,
                    1000,
                    false)),
        };

        await CreateDispatcher(agent, admission: admission).RunOnceAsync(CancellationToken.None);

        var persisted = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(FunctionInvocationState.Pending, persisted.State);
        Assert.Equal(1, persisted.AttemptNumber);
        Assert.Equal(Now.AddSeconds(1), persisted.NextAttemptAtUtc);
        Assert.Equal("function_revision_scaling", persisted.Error?.Code);
        Assert.Empty(agent.ReservedEndpoints);
        Assert.Empty(agent.ExecutedEndpoints);
        Assert.Empty(admission.ReleaseRequests);

        var retryAgent = new RecordingAgentClient();
        await CreateDispatcher(
                retryAgent,
                admission: new RecordingAdmissionCoordinator(),
                timeProvider: new FixedTimeProvider(Now.AddSeconds(1)))
            .RunOnceAsync(CancellationToken.None);

        var completed = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(FunctionInvocationState.Succeeded, completed.State);
        Assert.Equal(1, completed.AttemptNumber);
        Assert.Equal(1, Assert.Single(retryAgent.ReserveRequests).Attempt.AttemptNumber);
    }

    [Fact]
    public async Task Agent_capacity_before_start_defers_without_consuming_user_attempt()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(1, []));
        await InsertAsync(subject, invocation);
        var agent = new RecordingAgentClient
        {
            ReserveHandler = (_, _) => Task.FromResult(
                new FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>(
                    HttpStatusCode.TooManyRequests,
                    Value: null,
                    Error: new FunctionProtocolError(
                        PoleFunctionProtocolErrors.CapacityExhausted,
                        "Agent capacity is exhausted.",
                        Retryable: true))),
        };
        var admission = new RecordingAdmissionCoordinator();

        await CreateDispatcher(agent, [FirstEndpoint, SecondEndpoint], admission).RunOnceAsync(CancellationToken.None);

        var persisted = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(FunctionInvocationState.Pending, persisted.State);
        Assert.Equal(1, persisted.AttemptNumber);
        Assert.Equal(PoleFunctionProtocolErrors.CapacityExhausted, persisted.Error?.Code);
        Assert.Equal(Now.AddSeconds(1), persisted.NextAttemptAtUtc);
        Assert.Equal(2, agent.ReservedEndpoints.Count);
        Assert.Empty(agent.ExecutedEndpoints);
        Assert.Single(admission.ReleaseRequests);
    }

    [Fact]
    public async Task Activation_failure_defers_without_consuming_user_attempt()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(1, []));
        await InsertAsync(subject, invocation);
        var agent = new RecordingAgentClient();
        var admission = new RecordingAdmissionCoordinator();

        await CreateDispatcher(agent, endpoints: [], admission: admission, activator: new FailingActivator())
            .RunOnceAsync(CancellationToken.None);

        var persisted = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(FunctionInvocationState.Pending, persisted.State);
        Assert.Equal(1, persisted.AttemptNumber);
        Assert.Equal("activation_failed", persisted.Error?.Code);
        Assert.Equal(Now.AddSeconds(1), persisted.NextAttemptAtUtc);
        Assert.Empty(agent.ReservedEndpoints);
        Assert.Single(admission.ReleaseRequests);
    }

    [Theory]
    // The drain limit of this revision is 210 seconds.
    [InlineData("silent", 209, FunctionInvocationState.Pending, 1)]
    [InlineData("silent", 210, FunctionInvocationState.RetryScheduled, 1)]
    [InlineData("invalid answer", 210, FunctionInvocationState.RetryScheduled, 1)]
    [InlineData("never ready", 210, FunctionInvocationState.RetryScheduled, 1)]
    // These say nothing about the revision, or it did answer.
    [InlineData("coordinator unavailable", 210, FunctionInvocationState.Pending, 1)]
    [InlineData("full", 210, FunctionInvocationState.Pending, 1)]
    [InlineData("one silent, one full", 210, FunctionInvocationState.Pending, 2)]
    public async Task Unanswered_try_counts_as_an_attempt_only_after_the_drain_limit(
        string state,
        int secondsAfterReplacement,
        FunctionInvocationState expected,
        int endpoints)
    {
        var subject = CreateReplacedSubject(Now.AddSeconds(-secondsAfterReplacement));
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(2, [5]));
        await InsertAsync(subject, invocation);
        var never = state is "never ready" or "coordinator unavailable";

        await CreateDispatcher(
                CreateRefusingAgent(state),
                never ? [] : new[] { FirstEndpoint, SecondEndpoint }.Take(endpoints).ToArray(),
                activator: state == "never ready"
                    ? new FailingActivator(new FunctionActivationTimedOut("No pod became ready."))
                    : new FailingActivator())
            .RunOnceAsync(CancellationToken.None);

        var persisted = await LoadAsync(invocation);
        Assert.Equal(expected, persisted.State);
        Assert.Equal(1, persisted.AttemptNumber);
        Assert.Equal(Now.AddSeconds(5), persisted.NextAttemptAtUtc);
        Assert.Null(persisted.Lease);
    }

    [Fact]
    public async Task Pod_that_accepts_the_connection_and_never_answers_counts_as_an_attempt_after_the_drain_limit()
    {
        var subject = CreateReplacedSubject(DateTimeOffset.UtcNow.AddMinutes(-10));
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(1, []));
        await InsertAsync(subject, invocation);
        var agent = new RecordingAgentClient { BlockReservationUntilCancellation = true };

        await CreateDispatcher(agent, options: DeadlineTestOptions(), timeProvider: TimeProvider.System)
            .RunOnceAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        var persisted = await LoadAsync(invocation);
        Assert.Equal(FunctionInvocationState.Failed, persisted.State);
        Assert.Equal("execution_deadline_exceeded", persisted.Error?.Code);
    }

    [Fact]
    public async Task Run_of_a_silent_replaced_revision_ends_with_its_retry_policy()
    {
        var subject = CreateReplacedSubject(Now.AddMinutes(-10));
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(3, [5]));
        await InsertAsync(subject, invocation);
        var agent = CreateRefusingAgent("silent");

        for (var pass = 0; pass < 4; pass++)
            await CreateDispatcher(agent, timeProvider: new FixedTimeProvider(Now.AddSeconds(10 * pass)))
                .RunOnceAsync(CancellationToken.None);

        var persisted = await LoadAsync(invocation);
        Assert.Equal(FunctionInvocationState.Failed, persisted.State);
        Assert.Equal(3, persisted.AttemptNumber);
        Assert.Equal(3, agent.ReserveRequests.Count);
    }

    [Theory]
    [InlineData(-1, true, FunctionInvocationState.Succeeded)]
    [InlineData(0, true, FunctionInvocationState.Failed)]
    // Replaced before the moment was stored.
    [InlineData(0, false, FunctionInvocationState.Succeeded)]
    public async Task Replaced_revision_starts_no_attempt_24_hours_later(
        int secondsFromTheEnd,
        bool momentIsStored,
        FunctionInvocationState expected)
    {
        var subject = CreateReplacedSubject(Now.AddHours(-24).AddSeconds(-secondsFromTheEnd));
        var invocation = CreateInvocation(subject);
        await InsertAsync(subject, invocation);
        if (!momentIsStored)
            await DbContext.FunctionRevisions.UpdateOneAsync(
                revision => revision.Id == subject.Revision.Id,
                Builders<FunctionRevision>.Update.Unset("Status.DrainingSinceUtc"));
        var agent = new RecordingAgentClient();

        await CreateDispatcher(agent).RunOnceAsync(CancellationToken.None);

        var persisted = await LoadAsync(invocation);
        Assert.Equal(expected, persisted.State);
        if (expected == FunctionInvocationState.Failed)
        {
            Assert.Equal("revision_unavailable", persisted.Error?.Code);
            Assert.Empty(agent.ReserveRequests);
        }
    }

    [Fact]
    public async Task Long_backoff_does_not_keep_a_replaced_revision_longer_than_24_hours()
    {
        var replacedAt = Now.AddHours(-23);
        var subject = CreateReplacedSubject(replacedAt);
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(10, [86_400]));
        await InsertAsync(subject, invocation);
        var agent = CreateRefusingAgent("full");

        await CreateDispatcher(agent).RunOnceAsync(CancellationToken.None);
        Assert.Equal(replacedAt.AddHours(24), (await LoadAsync(invocation)).NextAttemptAtUtc);

        await CreateDispatcher(agent, timeProvider: new FixedTimeProvider(replacedAt.AddHours(24)))
            .RunOnceAsync(CancellationToken.None);
        Assert.Equal(FunctionInvocationState.Failed, (await LoadAsync(invocation)).State);
        Assert.Single(agent.ReserveRequests);
    }

    [Fact]
    public async Task Blocking_agent_reservation_is_cancelled_at_execution_deadline_and_deferred()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(1, []));
        await InsertAsync(subject, invocation);
        var agent = new RecordingAgentClient { BlockReservationUntilCancellation = true };
        var admission = new RecordingAdmissionCoordinator();

        await CreateDispatcher(
                agent,
                admission: admission,
                options: DeadlineTestOptions(),
                timeProvider: TimeProvider.System)
            .RunOnceAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(agent.ReservationCancellationObserved);
        var persisted = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(FunctionInvocationState.Pending, persisted.State);
        Assert.Equal(1, persisted.AttemptNumber);
        Assert.Equal("execution_deadline_exceeded", persisted.Error?.Code);
        Assert.NotNull(persisted.NextAttemptAtUtc);
        Assert.Null(persisted.Lease);
        Assert.Empty(agent.ExecutedEndpoints);
        Assert.Single(admission.ReleaseRequests);
    }

    [Fact]
    public async Task Blocking_agent_execution_is_cancelled_at_deadline_and_left_ambiguous()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(1, []));
        await InsertAsync(subject, invocation);
        var agent = new RecordingAgentClient { BlockExecutionUntilCancellation = true };
        var admission = new RecordingAdmissionCoordinator();

        await CreateDispatcher(
                agent,
                admission: admission,
                options: DeadlineTestOptions(),
                timeProvider: TimeProvider.System)
            .RunOnceAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(agent.ExecutionCancellationObserved);
        var persisted = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(FunctionInvocationState.Dispatching, persisted.State);
        Assert.Equal(1, persisted.AttemptNumber);
        Assert.NotNull(persisted.Lease);
        Assert.Empty(agent.ObservedEndpoints);
        Assert.Single(admission.ReleaseRequests);
    }

    [Fact]
    public async Task Blocking_agent_observation_is_cancelled_at_execution_deadline()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(1, []));
        await InsertAsync(subject, invocation);
        var agent = new RecordingAgentClient
        {
            BlockObservationUntilCancellation = true,
            StartedAtUtc = DateTimeOffset.UtcNow,
        };
        var admission = new RecordingAdmissionCoordinator();

        await CreateDispatcher(
                agent,
                admission: admission,
                options: DeadlineTestOptions(),
                timeProvider: TimeProvider.System)
            .RunOnceAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(agent.ObservationCancellationObserved);
        var persisted = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(FunctionInvocationState.Running, persisted.State);
        Assert.Equal(1, persisted.AttemptNumber);
        Assert.NotNull(persisted.Lease);
        Assert.Single(admission.ReleaseRequests);
    }

    [Fact]
    public async Task Lost_admission_lease_cancels_pre_start_agent_call_without_consuming_attempt()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(1, []));
        await InsertAsync(subject, invocation);
        var agent = new RecordingAgentClient { BlockReservationUntilCancellation = true };
        var admission = new RecordingAdmissionCoordinator
        {
            TokenExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(3),
        };
        var options = DeadlineTestOptions();
        options.ExecutionTimeoutSeconds = 10;

        await CreateDispatcher(agent, admission: admission, options: options, timeProvider: TimeProvider.System)
            .RunOnceAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(agent.ReservationCancellationObserved);
        var persisted = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(FunctionInvocationState.Pending, persisted.State);
        Assert.Equal(1, persisted.AttemptNumber);
        Assert.Equal("function_coordination_lost", persisted.Error?.Code);
        Assert.Null(persisted.Lease);
        Assert.Empty(agent.ExecutedEndpoints);
    }

    [Theory]
    [InlineData(ResourceDeploymentStatus.Reconciling, FunctionInvocationState.Succeeded)]
    [InlineData(ResourceDeploymentStatus.Failed, FunctionInvocationState.Pending)]
    public async Task Timer_call_runs_while_the_deployment_reconciles_but_waits_after_it_failed(
        ResourceDeploymentStatus status,
        FunctionInvocationState expected)
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject);
        await InsertAsync(subject, invocation);
        var placementResolver = new FunctionResourcePlacementResolver((request, _) =>
            Task.FromResult<ResourceDeploymentRuntimePlacementDto?>(
                new ResourceDeploymentRuntimePlacementDto(
                    request.DeploymentId,
                    request.ResourceId,
                    subject.App.Placement.RuntimeCellId,
                    subject.App.Placement.DeploymentTargetId,
                    "pole-tenant-rg",
                    DeploymentRevision: 1,
                    DesiredGeneration: 1,
                    Compute: null!,
                    status,
                    ResourceDeploymentDesiredOperation.Apply,
                    "507f1f77bcf86cd799439044",
                    ServesAppliedGeneration: false)));

        await CreateDispatcher(new RecordingAgentClient(), placementResolver: placementResolver)
            .RunOnceAsync(CancellationToken.None);

        var persisted = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(expected, persisted.State);
        Assert.Null(persisted.Lease);
    }

    private static FunctionTimerOptions DeadlineTestOptions() => new()
    {
        BatchSize = 10,
        DispatchLeaseSeconds = 180,
        ExecutionTimeoutSeconds = 1,
    };

    private FunctionInvocationDispatcher CreateDispatcher(
        RecordingAgentClient agent,
        IReadOnlyList<FunctionEndpoint>? endpoints = null,
        RecordingAdmissionCoordinator? admission = null,
        FunctionTimerOptions? options = null,
        TimeProvider? timeProvider = null,
        IFunctionRevisionActivator? activator = null,
        IFunctionResourcePlacementResolver? placementResolver = null)
    {
        var snapshot = new FunctionEndpointSnapshot(
            new FunctionServiceKey("507f1f77bcf86cd799439093", "pole-tenant-rg", "function-cleanup-agent"),
            (endpoints ?? [FirstEndpoint]).ToImmutableArray(),
            Now);
        var time = timeProvider ?? new FixedTimeProvider(Now);
        return new FunctionInvocationDispatcher(
            new MongoLoadExpiredFunctionInvocations(DbContext.FunctionInvocations).InvokeAsync,
            new MongoClaimNextFunctionInvocation(DbContext.FunctionInvocations, time).InvokeAsync,
            new MongoLoadFunctionInvocationDispatchSubject(DbContext.FunctionApps, DbContext.FunctionRevisions, time)
                .InvokeAsync,
            new MongoPersistFunctionInvocationTransition(
                Fixture.Client,
                DbContext.FunctionInvocations,
                DbContext.FunctionMeterEvents).InvokeAsync,
            new StubEndpointRegistry(snapshot),
            new SnapshotOrderEndpointSelector(),
            placementResolver ?? new FixedPlacementResolver(),
            activator ?? new UnexpectedActivator(),
            agent,
            admission ?? new RecordingAdmissionCoordinator(),
            options ?? new FunctionTimerOptions
            {
                BatchSize = 10,
                DispatchLeaseSeconds = 180,
                ExecutionTimeoutSeconds = 10,
            },
            new FunctionGatewayOptions(),
            time,
            NullLogger<FunctionInvocationDispatcher>.Instance);
    }

    private Task<FunctionInvocation> LoadAsync(FunctionInvocation invocation) =>
        DbContext.FunctionInvocations.Find(candidate => candidate.Id == invocation.Id).SingleAsync();

    private FunctionSubject CreateReplacedSubject(DateTimeOffset replacedAtUtc)
    {
        var subject = CreateSubject();
        return subject with { Revision = subject.Revision.Drain(replacedAtUtc) };
    }

    private static RecordingAgentClient CreateRefusingAgent(string state) => new()
    {
        ReserveHandler = (endpoint, request) =>
            state == "silent" || (state == "one silent, one full" && endpoint == FirstEndpoint)
                ? throw new HttpRequestException("No answer.")
                : Task.FromResult(
                    state == "invalid answer"
                        ? new FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>(
                            HttpStatusCode.OK,
                            new ReserveFunctionAttemptResponse(
                                "another-attempt",
                                "reservation-token",
                                Now,
                                Now.AddSeconds(5),
                                IsReplay: false),
                            Error: null)
                        : new FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>(
                            HttpStatusCode.TooManyRequests,
                            Value: null,
                            Error: new FunctionProtocolError(
                                PoleFunctionProtocolErrors.CapacityExhausted,
                                "Agent capacity is exhausted.",
                                Retryable: true))),
    };

    private async Task InsertAsync(FunctionSubject subject, FunctionInvocation invocation)
    {
        await DbContext.FunctionApps.InsertOneAsync(subject.App);
        await DbContext.FunctionRevisions.InsertOneAsync(subject.Revision);
        await DbContext.FunctionInvocations.InsertOneAsync(invocation);
    }

    private static FunctionInvocation CreateInvocation(
        FunctionSubject subject,
        FunctionRetryPolicy? retry = null,
        string? tenantId = null) => FunctionInvocation.CreateTimer(
        tenantId ?? subject.App.TenantId,
        subject.App.Id,
        subject.Revision.Id,
        subject.Trigger.TriggerId,
        "cleanup",
        subject.Trigger.ScheduleVersion,
        Now.AddMinutes(-1),
        retry ?? subject.Trigger.Retry,
        Now.AddMinutes(-1),
        isPastDue: true,
        missedOccurrenceCount: 1);

    private FunctionSubject CreateSubject()
    {
        var spec = new FunctionRevisionSpecInput(
            new FunctionImage("registry.example", "team/functions", "v1", Digest: null, PullSecretName: null),
            PoleFunctionProtocol.Version,
            new FunctionConfiguration(
                ImmutableDictionary<string, string>.Empty,
                ImmutableDictionary<string, FunctionSecretReference>.Empty),
            new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
            new FunctionScalingPolicy(0, 5, 4, 8, 30, 30),
            [
                new FunctionHandlerSpec(
                    "cleanup",
                    1,
                    new TimerFunctionTriggerSpec(
                        "",
                        "* * * * *",
                        "UTC",
                        TimerConcurrencyPolicy.Forbid,
                        TimerMisfirePolicy.FireOnce,
                        ScheduleVersion: 1,
                        Retry: new FunctionRetryPolicy(3, [5, 30]))),
            ], InternetAccess: false);
        var created = FunctionAppFactory.Create(
            Data.TenantId,
            "group-1",
            new FunctionPlacementIdentity(
                "507f1f77bcf86cd799439091",
                "507f1f77bcf86cd799439092",
                "507f1f77bcf86cd799439093"),
            "cleanup",
            "cleanup",
            spec,
            [],
            Now.AddMinutes(-5));
        var appId = created.FunctionApp.Id;
        var revisionId = created.Revision.Id;
        var app = created.FunctionApp with
        {
            Id = appId,
            ActiveRevisionId = revisionId,
            PendingRevisionId = null,
            Status = FunctionAppStatus.Ready,
        };
        var revision = (created.Revision with
            {
                Id = revisionId,
                FunctionAppId = appId,
            }).MarkReady(Now.AddMinutes(-4))
            .Activate();
        var trigger = Assert.IsType<TimerFunctionTriggerSpec>(revision.Spec.Handlers.Single().Trigger);
        return new FunctionSubject(app, revision, trigger);
    }

    private static FunctionAgentProtocolResponse<FunctionAttemptStatusResponse> SuccessfulCompletion(
        FunctionEndpoint endpoint,
        string attemptId) => new(
        HttpStatusCode.OK,
        new FunctionAttemptStatusResponse(
            endpoint.TargetUid!,
            Now.AddSeconds(2),
            new CompletedFunctionAttemptStatus(
                attemptId,
                Now,
                Now.AddSeconds(2),
                FunctionAttemptOutcome.Succeeded,
                new TimerFunctionInvocationResult(),
                Failure: null)),
        Error: null);

    private static string MeterId(
        string invocationId,
        int attemptNumber,
        FunctionMeterEventPhase phase)
    {
        var value = string.Join('\n', "meter", invocationId, attemptNumber.ToString(), phase.ToString());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private static string CreateAttemptId(string invocationId, int attemptNumber) => Convert
        .ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{invocationId}:{attemptNumber}")))
        .ToLowerInvariant();

    private sealed record FunctionSubject(
        FunctionApp App,
        FunctionRevision Revision,
        TimerFunctionTriggerSpec Trigger
    );

    private sealed class StubEndpointRegistry(
        FunctionEndpointSnapshot snapshot
    ) : IFunctionEndpointRegistry
    {
        public FunctionEndpointSnapshot GetSnapshot(FunctionServiceKey service) => snapshot;

        public void ReplaceTarget(string deploymentTargetId, IEnumerable<V1EndpointSlice> slices) =>
            throw new NotSupportedException();

        public void ApplySlice(string deploymentTargetId, V1EndpointSlice slice) => throw new NotSupportedException();

        public void DeleteSlice(
            string deploymentTargetId,
            string @namespace,
            string sliceName) => throw new NotSupportedException();

        public void RemoveTarget(string deploymentTargetId) => throw new NotSupportedException();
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
                "pole-tenant-rg",
                "507f1f77bcf86cd799439044"));
    }

    private sealed class SnapshotOrderEndpointSelector : IFunctionEndpointSelector
    {
        public IReadOnlyList<FunctionEndpoint> Order(FunctionEndpointSnapshot snapshot) => snapshot.Endpoints;
    }

    private sealed class UnexpectedActivator : IFunctionRevisionActivator
    {
        public Task<FunctionRevisionActivationOutcome> EnsureActiveAsync(
            FunctionRevisionInKubernetes subject,
            CancellationToken cancellationToken = default,
            bool forceScaleFence = false) =>
            throw new InvalidOperationException("A ready endpoint snapshot should not activate the revision.");
    }

    private sealed class FailingActivator(
        FunctionRevisionActivationError? error = null
    ) : IFunctionRevisionActivator
    {
        public Task<FunctionRevisionActivationOutcome> EnsureActiveAsync(
            FunctionRevisionInKubernetes subject,
            CancellationToken cancellationToken = default,
            bool forceScaleFence = false) => Task.FromResult<FunctionRevisionActivationOutcome>(
            error ?? new FunctionRevisionActivationError(
                new FunctionActivationCoordinatorUnavailable("Function activation is temporarily unavailable.")));
    }

    private sealed class RecordingAdmissionCoordinator : IFunctionAdmissionCoordinator
    {
        public List<(FunctionRevisionCoordinationKey Key, FunctionAdmissionRequest Request, FunctionAdmissionToken Token
            )> AcquireRequests { get; } = [];

        public List<(FunctionRevisionCoordinationKey Key, FunctionAdmissionReleaseRequest Request)> ReleaseRequests
        {
            get;
        } = [];

        public Func<FunctionRevisionCoordinationKey, FunctionAdmissionRequest, Task<FunctionAdmissionDecision>>?
            AcquireHandler { get; init; }

        public DateTimeOffset TokenExpiresAtUtc { get; init; } = Now.AddYears(1);

        public async Task<FunctionAdmissionDecision> AcquireAsync(
            FunctionRevisionCoordinationKey key,
            FunctionAdmissionRequest request,
            CancellationToken cancellationToken = default)
        {
            if (AcquireHandler is not null)
                return await AcquireHandler(key, request);
            var token = new FunctionAdmissionToken(
                request.AdmissionId,
                Guid.NewGuid().ToString("N"),
                "coordinator-1",
                TokenExpiresAtUtc);
            AcquireRequests.Add((key, request, token));
            return new FunctionAdmissionDecision(
                FunctionAdmissionDecisionKind.Granted,
                token,
                FunctionAdmissionRejection.None,
                0,
                false);
        }

        public Task<FunctionAdmissionRenewalDecision> RenewAsync(
            FunctionRevisionCoordinationKey key,
            FunctionAdmissionRenewalRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionAdmissionReleaseDecision> ReleaseAsync(
            FunctionRevisionCoordinationKey key,
            FunctionAdmissionReleaseRequest request,
            CancellationToken cancellationToken = default)
        {
            ReleaseRequests.Add((key, request));
            return Task.FromResult(FunctionAdmissionReleaseDecision.Released);
        }

        public Task<FunctionRevisionCoordinatorSnapshot> GetSnapshotAsync(
            FunctionRevisionCoordinationKey key,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecordingAgentClient : IFunctionAgentClient
    {
        public List<FunctionEndpoint> ReservedEndpoints { get; } = [];
        public List<FunctionEndpoint> ExecutedEndpoints { get; } = [];
        public List<FunctionEndpoint> ObservedEndpoints { get; } = [];
        public List<ReserveFunctionAttemptRequest> ReserveRequests { get; } = [];
        public List<ExecuteFunctionAttemptRequest> ExecuteRequests { get; } = [];
        public bool BlockReservationUntilCancellation { get; init; }
        public bool BlockExecutionUntilCancellation { get; init; }
        public bool BlockObservationUntilCancellation { get; init; }
        public bool ReservationCancellationObserved { get; private set; }
        public bool ExecutionCancellationObserved { get; private set; }
        public bool ObservationCancellationObserved { get; private set; }
        public DateTimeOffset StartedAtUtc { get; init; } = Now;

        public Func<FunctionEndpoint, ReserveFunctionAttemptRequest,
            Task<FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>>>? ReserveHandler { get; init; }

        public Func<FunctionEndpoint, string, ExecuteFunctionAttemptRequest,
            Task<FunctionAgentProtocolResponse<StartFunctionAttemptResponse>>>? ExecuteHandler { get; init; }

        public Func<FunctionEndpoint, string, Task<FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>>>?
            ObserveHandler { get; init; }

        public Task<FunctionAgentProtocolResponse<FunctionAgentMetadataResponse>> GetMetadataAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            CancellationToken cancellationToken) => throw new NotSupportedException();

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
            CancellationToken cancellationToken)
        {
            ReservedEndpoints.Add(endpoint);
            ReserveRequests.Add(request);
            if (BlockReservationUntilCancellation)
                return BlockReservationAsync(cancellationToken);
            return ReserveHandler?.Invoke(endpoint, request) ?? Task.FromResult(
                new FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>(
                    HttpStatusCode.OK,
                    new ReserveFunctionAttemptResponse(
                        request.Attempt.AttemptId,
                        "reservation-token",
                        Now,
                        Now.AddSeconds(5),
                        IsReplay: false),
                    Error: null));
        }

        public Task<FunctionAgentProtocolResponse<StartFunctionAttemptResponse>> ExecuteAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            string attemptId,
            ExecuteFunctionAttemptRequest request,
            CancellationToken cancellationToken)
        {
            ExecutedEndpoints.Add(endpoint);
            ExecuteRequests.Add(request);
            if (BlockExecutionUntilCancellation)
                return BlockExecutionAsync(cancellationToken);
            return ExecuteHandler?.Invoke(endpoint, attemptId, request) ?? Task.FromResult(
                new FunctionAgentProtocolResponse<StartFunctionAttemptResponse>(
                    HttpStatusCode.Accepted,
                    new StartFunctionAttemptResponse(
                        attemptId,
                        StartedAtUtc,
                        IsReplay: false,
                        StatusUrl: PoleFunctionProtocol.AttemptStatusPath(attemptId)),
                    Error: null));
        }

        public Task<FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>> ObserveAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            string attemptId,
            int waitUpToMilliseconds,
            CancellationToken cancellationToken)
        {
            ObservedEndpoints.Add(endpoint);
            if (BlockObservationUntilCancellation)
                return BlockObservationAsync(cancellationToken);
            return ObserveHandler?.Invoke(endpoint, attemptId) ??
                Task.FromResult(SuccessfulCompletion(endpoint, attemptId));
        }

        private async Task<FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>> BlockReservationAsync(
            CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("An infinite Agent reservation delay completed unexpectedly.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ReservationCancellationObserved = true;
                throw;
            }
        }

        private async Task<FunctionAgentProtocolResponse<StartFunctionAttemptResponse>> BlockExecutionAsync(
            CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("An infinite Agent execution delay completed unexpectedly.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ExecutionCancellationObserved = true;
                throw;
            }
        }

        private async Task<FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>> BlockObservationAsync(
            CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("An infinite Agent observation delay completed unexpectedly.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ObservationCancellationObserved = true;
                throw;
            }
        }
    }

    private sealed class FixedTimeProvider(
        DateTimeOffset now
    ) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
