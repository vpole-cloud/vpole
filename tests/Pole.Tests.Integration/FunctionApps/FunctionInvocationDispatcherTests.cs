// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using k8s.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Functions.Application.Runtime.Metering;
using Pole.Features.Functions.Application.Runtime.Timers;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Activation;
using Pole.Features.Functions.Runtime.Agent;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Gateway;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Metering;
using Pole.Features.Functions.Runtime.Timers;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Functions.Protocol;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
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
        var clock = new FixedTimeProvider(Now);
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
                clock.Advance(TimeSpan.FromSeconds(2));
                return SuccessfulCompletion(endpoint, attemptId);
            },
        };

        var admission = new RecordingAdmissionCoordinator();
        await CreateDispatcher(agent, admission: admission, timeProvider: clock).RunOnceAsync(CancellationToken.None);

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
        var clock = new FixedTimeProvider(Now);
        var agent = CreateFailingAgent(Now.AddSeconds(2), () => clock.Advance(TimeSpan.FromSeconds(2)));

        await CreateDispatcher(agent, timeProvider: clock).RunOnceAsync(CancellationToken.None);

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

    /// <remarks>The scale down of a serving revision may end long before its lease, so the run does not wait for that.</remarks>
    [Theory]
    [InlineData(FunctionAdmissionRejection.RevisionQuiescing, 1000)]
    [InlineData(FunctionAdmissionRejection.ScaleDownUnfinished, 300_000)]
    public async Task Admission_rejection_with_one_user_attempt_defers_without_consuming_attempt_budget(
        FunctionAdmissionRejection rejection,
        int retryAfterMilliseconds)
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
                    rejection,
                    retryAfterMilliseconds,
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

    [Fact]
    public async Task Run_that_could_not_start_the_function_keeps_the_reason()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject);
        await InsertAsync(subject, invocation);

        await CreateDispatcher(
                new RecordingAgentClient(),
                endpoints: [],
                activator: new FailingActivator(new FunctionActivationTimedOut("Too late.", "ErrImagePull")))
            .RunOnceAsync(CancellationToken.None);

        Assert.Equal(
            new FunctionInvocationError("activation_failed", "Too late.", Retryable: true, "ErrImagePull"),
            (await LoadAsync(invocation)).Error);
    }

    /// <summary>The console trusts the reason, so the container must not be able to choose it.</summary>
    [Fact]
    public async Task Container_can_choose_the_code_and_the_message_but_not_the_reason()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject);
        await InsertAsync(subject, invocation);
        // The answer goes through the JSON of the protocol, as it does from a real container.
        var failure = JsonSerializer.Deserialize<FunctionAttemptFailure>(
            """{"code":"activation_failed","message":"My words.","origin":"user","reason":"ErrImagePull"}""",
            PoleFunctionProtocolJson.CreateOptions())!;

        await CreateDispatcher(CreateFailingAgent(Now.AddSeconds(2), failure: failure))
            .RunOnceAsync(CancellationToken.None);

        Assert.Equal(
            new FunctionInvocationError("activation_failed", "My words.", Retryable: true, Reason: null),
            (await LoadAsync(invocation)).Error);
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
        var placementResolver = PlacementResolver(subject, status, keepsServingWithoutAnswer: false);

        await CreateDispatcher(new RecordingAgentClient(), placementResolver: placementResolver)
            .RunOnceAsync(CancellationToken.None);

        var persisted = await DbContext.FunctionInvocations
            .Find(candidate => candidate.Id == invocation.Id)
            .SingleAsync();
        Assert.Equal(expected, persisted.State);
        Assert.Null(persisted.Lease);
    }

    [Theory]
    [InlineData(true, false, FunctionInvocationState.Succeeded)]
    [InlineData(false, false, FunctionInvocationState.Pending)]
    [InlineData(true, true, FunctionInvocationState.Pending)]
    public async Task Timer_call_uses_only_a_running_pod_while_the_cluster_does_not_answer(
        bool hasReadyPod,
        bool requiresFence,
        FunctionInvocationState expected)
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject);
        await InsertAsync(subject, invocation);
        var admission = new RecordingAdmissionCoordinator
        {
            AcquireHandler = (_, request) => Task.FromResult(
                new FunctionAdmissionDecision(
                    FunctionAdmissionDecisionKind.Granted,
                    new FunctionAdmissionToken(request.AdmissionId, "lease", "coordinator-1", Now.AddYears(1)),
                    FunctionAdmissionRejection.None,
                    0,
                    requiresFence)),
        };

        // The activator of this dispatcher throws, so a start of a pod would not end with this error.
        await CreateDispatcher(
                new RecordingAgentClient(),
                hasReadyPod ? null : [],
                admission,
                placementResolver: PlacementResolver(
                    subject,
                    ResourceDeploymentStatus.Failed,
                    keepsServingWithoutAnswer: true))
            .RunOnceAsync(CancellationToken.None);

        var persisted = await LoadAsync(invocation);
        Assert.Equal(expected, persisted.State);
        Assert.Equal(1, persisted.AttemptNumber);
        Assert.Null(persisted.Lease);
        if (expected == FunctionInvocationState.Pending)
            Assert.Equal("function_placement_unavailable", persisted.Error?.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_of_one_tenant_does_not_delay_a_run_of_another_tenant(bool isLong)
    {
        var slow = CreateSubject();
        var other = CreateSubjectOfAnotherTenant("other");
        var slowRun = CreateInvocation(slow);
        var otherRun = CreateInvocation(other);
        await InsertAsync(slow, slowRun);
        var agent = new GatedAgent();
        if (isLong)
            agent.Hold(slowRun);
        var clock = new SweepClock();
        using var worker = new FunctionInvocationDispatcherWorker(
            CreateDispatcher(agent.Client),
            new FunctionTimerOptions(),
            clock,
            NullLogger<FunctionInvocationDispatcherWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await agent.StartOf(slowRun);
            // The other run becomes due just after the sweep that took the slow one.
            await InsertAsync(other, otherRun);
            clock.StartNextSweep();

            await EndOf(otherRun);
            Assert.Equal(FunctionInvocationState.Succeeded, (await LoadAsync(otherRun)).State);

            // A stop during the write of an end leaves a transaction open, and the drop of the database waits for it.
            agent.ReleaseAll();
            await EndOf(slowRun);
        }
        finally
        {
            agent.ReleaseAll();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Long_run_does_not_delay_the_recovery_of_an_expired_lease()
    {
        var slow = CreateSubject();
        var other = CreateSubjectOfAnotherTenant("other");
        var slowRun = CreateInvocation(slow);
        var expiredRun = CreateInvocation(other)
            .AcquireDispatchLease("stopped-server", "expired-lease", Now.AddMinutes(-20), Now.AddMinutes(-4));
        await InsertAsync(slow, slowRun);
        var agent = new GatedAgent();
        agent.Hold(slowRun);
        var dispatcher = CreateDispatcher(agent.Client);
        await SweepAsync(dispatcher);
        await agent.StartOf(slowRun);
        await InsertAsync(other, expiredRun);

        await SweepAsync(dispatcher);

        await EndOf(expiredRun);
        var recovered = await LoadAsync(expiredRun);
        Assert.Equal(FunctionInvocationState.Succeeded, recovered.State);
        Assert.Equal(2, recovered.AttemptNumber);
        Assert.Equal(FunctionInvocationState.Dispatching, (await LoadAsync(slowRun)).State);
        agent.ReleaseAll();
        await dispatcher.WaitForRunsAsync();
    }

    [Fact]
    public async Task Tenant_with_many_long_runs_leaves_places_for_others()
    {
        var busy = CreateSubject();
        var other = CreateSubjectOfAnotherTenant("other");
        var busyRuns = CreateDueRuns(busy, 10);
        var otherRun = CreateInvocation(other);
        await InsertAsync(busy, busyRuns);
        var agent = new GatedAgent();
        agent.Hold([.. busyRuns, otherRun]);
        var dispatcher = CreateDispatcher(agent.Client, options: Places(7));

        await SweepAsync(dispatcher);
        await SweepAsync(dispatcher);
        await InsertAsync(other, otherRun);
        await SweepAsync(dispatcher);

        await agent.StartOf(otherRun);
        var stored = await Task.WhenAll(busyRuns.Select(LoadAsync));
        // The oldest runs start; the others wait in the database, where another server can take them.
        Assert.All(stored[..4], run => Assert.Equal(FunctionInvocationState.Dispatching, run.State));
        Assert.All(
            stored[4..],
            run =>
            {
                Assert.Equal(FunctionInvocationState.Pending, run.State);
                Assert.Null(run.Lease);
            });
        agent.ReleaseAll();
        await dispatcher.WaitForRunsAsync();
    }

    [Fact]
    public async Task Tenants_with_many_due_runs_share_the_places_evenly()
    {
        var tenants = Enumerable.Range(0, 5).Select(index => CreateSubjectOfAnotherTenant($"tenant-{index}")).ToArray();
        // The first tenant has the oldest runs, and so on.
        var runs = tenants.Select((tenant, index) => CreateDueRuns(tenant, 10, Now.AddHours(index - 10))).ToArray();
        for (var index = 0; index < tenants.Length; index++)
            await InsertAsync(tenants[index], runs[index]);
        var late = CreateSubjectOfAnotherTenant("late");
        var lateRun = CreateInvocation(late);
        var agent = new GatedAgent();
        agent.Hold([.. runs.SelectMany(tenantRuns => tenantRuns), lateRun]);
        var dispatcher = CreateDispatcher(agent.Client, options: Places(10));

        await SweepAsync(dispatcher);

        var started = new List<int>();
        foreach (var tenant in tenants)
            started.Add((int)await CountClaimedAsync(tenant));
        Assert.Equal([2, 2, 2, 2, 1], started);

        await InsertAsync(late, lateRun);
        await SweepAsync(dispatcher);
        await agent.StartOf(lateRun);
        agent.ReleaseAll();
        await dispatcher.WaitForRunsAsync();
    }

    [Fact]
    public async Task Retry_that_has_waited_longer_goes_before_a_new_run()
    {
        var subject = CreateSubject();
        var firstTry = Now.AddHours(-2);
        var retry = (CreateInvocation(subject) with { CreatedAtUtc = firstTry, UpdatedAtUtc = firstTry })
            .AcquireDispatchLease("dispatcher", "lease", firstTry, firstTry.AddMinutes(5))
            .ScheduleRetry(
                "lease",
                Now.AddHours(-1),
                FunctionInvocationError.Create("dependency_busy", "Try again.", retryable: true),
                firstTry.AddMinutes(1));
        var newRun = Assert.Single(CreateDueRuns(subject, 1, Now.AddSeconds(-30)));
        await InsertAsync(subject, retry, newRun);

        await CreateDispatcher(new RecordingAgentClient(), options: Places(1)).RunOnceAsync(CancellationToken.None);

        Assert.Equal(FunctionInvocationState.Succeeded, (await LoadAsync(retry)).State);
        Assert.Equal(FunctionInvocationState.Pending, (await LoadAsync(newRun)).State);
    }

    [Fact]
    public async Task Run_that_a_person_started_is_executed_and_repeated_after_a_failure_like_a_planned_one()
    {
        var subject = CreateSubject();
        var ada = new FunctionInvocationStarter("ada-id", "ada@example.test");
        var run = FunctionInvocation.Start(CreateTimer(subject), "key-1", ada, Now);
        await InsertAsync(subject, run);
        var clock = new FixedTimeProvider(Now);
        var failing = CreateFailingAgent(Now);
        var succeeding = CreateSucceedingAgent(Now.AddSeconds(5), Now.AddSeconds(5));

        await CreateDispatcher(failing, timeProvider: clock).RunOnceAsync(CancellationToken.None);
        var failed = await LoadAsync(run);
        clock.Advance(TimeSpan.FromSeconds(5));
        await CreateDispatcher(succeeding, timeProvider: clock).RunOnceAsync(CancellationToken.None);
        var repeated = await LoadAsync(run);

        Assert.Equal(FunctionInvocationState.RetryScheduled, failed.State);
        Assert.Equal(Now.AddSeconds(5), failed.NextAttemptAtUtc);
        Assert.Equal(FunctionInvocationState.Succeeded, repeated.State);
        Assert.Equal(2, repeated.AttemptNumber);
        Assert.Equal(ada, repeated.StartedBy);
        // Both attempts are the same occurrence for the handler, planned for the time of the start.
        foreach (var agent in new[] { failing, succeeding })
        {
            var payload = Assert.IsType<TimerFunctionInvocationPayload>(Assert.Single(agent.ExecuteRequests).Payload);
            Assert.Equal(run.Id, payload.OccurrenceId);
            Assert.Equal(Now, payload.ScheduledForUtc);
            Assert.False(payload.IsPastDue);
            Assert.Equal(0, payload.MissedOccurrenceCount);
        }
    }

    [Theory]
    [InlineData(-30 * 86_400)]
    [InlineData(170)]
    [InlineData(365 * 86_400)]
    public async Task Clock_of_the_pod_does_not_change_the_backoff(int podIsAheadBySeconds)
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject);
        await InsertAsync(subject, invocation);
        var podTime = Now.AddSeconds(podIsAheadBySeconds);

        await CreateDispatcher(CreateFailingAgent(podTime)).RunOnceAsync(CancellationToken.None);

        var persisted = await LoadAsync(invocation);
        Assert.Equal(FunctionInvocationState.RetryScheduled, persisted.State);
        Assert.Equal(Now.AddSeconds(5), persisted.NextAttemptAtUtc);
        Assert.Equal(Now, persisted.UpdatedAtUtc);
        var completed = await DbContext.FunctionMeterEvents
            .Find(meter => meter.InvocationId == invocation.Id && meter.Phase == FunctionMeterEventPhase.Completed)
            .SingleAsync();
        Assert.Equal(Now, completed.OccurredAtUtc);
    }

    [Fact]
    public async Task Retry_of_a_pod_that_reports_an_old_time_does_not_go_before_a_waiting_run()
    {
        var failing = CreateSubject();
        var other = CreateSubjectOfAnotherTenant("other");
        var failingRun = Assert.Single(CreateDueRuns(failing, 1, Now.AddHours(-1)));
        var otherRun = CreateInvocation(other);
        await InsertAsync(failing, failingRun);
        await InsertAsync(other, otherRun);
        await CreateDispatcher(CreateFailingAgent(Now.AddDays(-30)), options: Places(1))
            .RunOnceAsync(CancellationToken.None);
        Assert.Equal(FunctionInvocationState.RetryScheduled, (await LoadAsync(failingRun)).State);

        await CreateDispatcher(
                new RecordingAgentClient(),
                options: Places(1),
                timeProvider: new FixedTimeProvider(Now.AddMinutes(1)))
            .RunOnceAsync(CancellationToken.None);

        Assert.Equal(FunctionInvocationState.RetryScheduled, (await LoadAsync(failingRun)).State);
        Assert.Equal(FunctionInvocationState.Succeeded, (await LoadAsync(otherRun)).State);
    }

    [Fact]
    public async Task Pod_whose_clock_is_ahead_does_not_keep_a_replaced_revision_longer_than_24_hours()
    {
        var replacedAt = Now.AddHours(-23);
        var subject = CreateReplacedSubject(replacedAt);
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(10, [86_400]));
        await InsertAsync(subject, invocation);

        await CreateDispatcher(CreateFailingAgent(Now.AddSeconds(170))).RunOnceAsync(CancellationToken.None);

        Assert.Equal(replacedAt.AddHours(24), (await LoadAsync(invocation)).NextAttemptAtUtc);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-40 * 86_400, -40 * 86_400)]
    [InlineData(-2 * 3_600, -2 * 3_600)]
    [InlineData(-40 * 86_400, 0)]
    [InlineData(0, 14 * 60)]
    // Later than the end of the lease.
    [InlineData(20 * 60, 20 * 60)]
    [InlineData(0, 20 * 60)]
    public async Task Clock_of_the_pod_does_not_change_the_usage_of_a_timer_run(
        int startIsAheadBySeconds,
        int endIsAheadBySeconds)
    {
        var now = DateTimeOffset.Parse("2026-07-18T12:50:00Z");
        var time = new FixedTimeProvider(now);
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject);
        await InsertAsync(subject, invocation);
        var agent = CreateSucceedingAgent(now.AddSeconds(startIsAheadBySeconds), now.AddSeconds(endIsAheadBySeconds));

        await CreateDispatcher(agent, options: new FunctionTimerOptions(), timeProvider: time)
            .RunOnceAsync(CancellationToken.None);

        var run = await LoadAsync(invocation);
        Assert.Equal(FunctionInvocationState.Succeeded, run.State);
        Assert.Equal(now, run.AttemptStartedAtUtc);
        Assert.Equal(now, run.CompletedAtUtc);
        Assert.Equal(now.AddDays(7).UtcDateTime, run.ExpiresAtUtc);
        // A TTL index removes a record 30 days after this time, whether it has been counted or not.
        var expired = await DbContext.FunctionMeterEvents.CountDocumentsAsync(meter =>
            meter.AggregatedAtUtc == null && meter.OccurredAtUtcDateTime < now.AddDays(-30).UtcDateTime);
        Assert.Equal(0, expired);
        await AggregateUsageAsync(time);
        var hour = Assert.Single(
            await DbContext.FunctionUsageBuckets.Find(FilterDefinition<FunctionUsageBucket>.Empty).ToListAsync());
        Assert.Equal(DateTimeOffset.Parse("2026-07-18T12:00:00Z"), hour.HourUtc);
        Assert.Equal(1, hour.AttemptCount);
        Assert.Equal(1, hour.SucceededAttemptCount);
        // The server saw the whole attempt within one moment of its own clock.
        Assert.Equal(0, hour.ExecutionDurationMilliseconds);
    }

    /// <remarks>The server sees the attempt for 3 seconds. No value means that the pod sends no time.</remarks>
    [Theory]
    [InlineData(0, 2, 0, 2_000)]
    [InlineData(-7_200, -7_198, 0, 2_000)]
    [InlineData(-40 * 86_400, 2, 0, 3_000)]
    [InlineData(-40 * 86_400, 2, -2, 3_000)]
    [InlineData(2, 0, 0, 3_000)]
    [InlineData(null, 2, 0, 3_000)]
    [InlineData(0, null, 0, 3_000)]
    public async Task Execution_time_is_that_of_the_pod_but_never_longer_than_the_server_saw(
        int? startIsAheadBySeconds,
        int? endIsAheadBySeconds,
        int correctionOfTheServerSeconds,
        long expectedMilliseconds)
    {
        var clock = new FixedTimeProvider(Now);
        var subject = CreateSubject();
        await InsertAsync(subject, CreateInvocation(subject));
        var agent = CreateSucceedingAgent(
            startIsAheadBySeconds is { } start ? Now.AddSeconds(start) : default,
            endIsAheadBySeconds is { } end ? Now.AddSeconds(end) : default,
            () =>
            {
                clock.Advance(TimeSpan.FromSeconds(3));
                clock.CorrectDate(TimeSpan.FromSeconds(correctionOfTheServerSeconds));
            });

        await CreateDispatcher(agent, timeProvider: clock).RunOnceAsync(CancellationToken.None);

        var completed = await DbContext.FunctionMeterEvents
            .Find(meter => meter.Phase == FunctionMeterEventPhase.Completed)
            .SingleAsync();
        Assert.Equal(expectedMilliseconds, completed.ExecutionDurationMilliseconds);
    }

    /// <remarks>Execute and each status take 1 second, and saving the start takes 5.</remarks>
    [Theory]
    [InlineData(true, FunctionAttemptOutcome.Succeeded, 2)]
    [InlineData(true, FunctionAttemptOutcome.PermanentFailure, 2)]
    [InlineData(false, FunctionAttemptOutcome.Succeeded, 8)]
    [InlineData(false, FunctionAttemptOutcome.PermanentFailure, 8)]
    public async Task Clock_of_the_pod_does_not_change_the_usage_when_the_answer_to_execute_is_lost(
        bool firstStatusIsFinal,
        FunctionAttemptOutcome outcome,
        int endedAfterSeconds)
    {
        var clock = new FixedTimeProvider(Now);
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(1, []));
        await InsertAsync(subject, invocation);
        var podStart = Now.AddDays(-40);
        var observations = 0;
        var agent = new RecordingAgentClient
        {
            ExecuteHandler = (
                _, _,
                _) =>
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                throw new HttpRequestException("The answer to Execute is lost.");
            },
            ObserveHandler = (endpoint, attemptId) =>
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                FunctionAttemptStatus status = ++observations > 1 || firstStatusIsFinal
                    ? new CompletedFunctionAttemptStatus(
                        attemptId,
                        podStart,
                        Now.AddMinutes(20),
                        outcome,
                        outcome == FunctionAttemptOutcome.Succeeded ? new TimerFunctionInvocationResult() : null,
                        Failure: null)
                    : new StartedFunctionAttemptStatus(attemptId, podStart);
                return Task.FromResult(
                    new FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>(
                        HttpStatusCode.OK,
                        new FunctionAttemptStatusResponse(endpoint.TargetUid!, podStart, status),
                        Error: null));
            },
        };

        await CreateDispatcher(
                agent,
                timeProvider: clock,
                beforePersist: current =>
                {
                    if (current.State == FunctionInvocationState.Dispatching)
                        clock.Advance(TimeSpan.FromSeconds(5));
                    return Task.CompletedTask;
                })
            .RunOnceAsync(CancellationToken.None);

        var startedAtUtc = Now.AddSeconds(2);
        var endedAtUtc = Now.AddSeconds(endedAfterSeconds);
        var run = await LoadAsync(invocation);
        Assert.Equal(startedAtUtc, run.AttemptStartedAtUtc);
        Assert.Equal(endedAtUtc, run.CompletedAtUtc);
        var meters = await DbContext.FunctionMeterEvents
            .Find(FilterDefinition<FunctionMeterEvent>.Empty)
            .SortBy(meter => meter.Phase)
            .ToListAsync();
        Assert.Equal([startedAtUtc, endedAtUtc], meters.Select(meter => meter.OccurredAtUtc));
        Assert.Equal(endedAfterSeconds * 1_000, meters[1].ExecutionDurationMilliseconds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10 * 86_400)]
    public async Task Recovered_attempt_counts_from_the_start_the_server_saw_to_the_end_of_its_lease(
        int recoveredAfterSeconds)
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject, retry: new FunctionRetryPolicy(1, []));
        await InsertAsync(subject, invocation);
        var agent = new RecordingAgentClient
        {
            StartedAtUtc = Now.AddDays(-40),
            ObserveHandler = (_, _) => throw new HttpRequestException("The server loses the pod."),
        };
        await CreateDispatcher(agent).RunOnceAsync(CancellationToken.None);
        var abandoned = await LoadAsync(invocation);
        Assert.Equal(FunctionInvocationState.Running, abandoned.State);
        var recoveredAtUtc = abandoned.Lease!.ExpiresAtUtc.AddSeconds(recoveredAfterSeconds);

        await CreateDispatcher(new RecordingAgentClient(), timeProvider: new FixedTimeProvider(recoveredAtUtc))
            .RunOnceAsync(CancellationToken.None);

        var completed = await DbContext.FunctionMeterEvents
            .Find(meter => meter.Phase == FunctionMeterEventPhase.Completed)
            .SingleAsync();
        Assert.Equal(recoveredAtUtc, completed.OccurredAtUtc);
        Assert.Equal(
            (long)(abandoned.Lease.ExpiresAtUtc - Now).TotalMilliseconds,
            completed.ExecutionDurationMilliseconds);
    }

    [Fact]
    public async Task Repeated_start_and_end_of_a_run_keep_the_first_time()
    {
        var subject = CreateSubject();
        var leased = CreateInvocation(subject, retry: new FunctionRetryPolicy(1, []))
            .AcquireDispatchLease("server-1", "lease", Now, Now.AddMinutes(3));
        await InsertAsync(subject, leased);
        PersistFunctionInvocationTransition persist = new MongoPersistFunctionInvocationTransition(
            new MongoRunTransaction(Fixture.Client),
            DbContext.FunctionInvocations,
            DbContext.FunctionMeterEvents).InvokeAsync;

        Task<bool> StartAsync(DateTimeOffset at)
        {
            var running = leased.MarkRunning("lease", at);
            return persist(leased, running, FunctionMeterEvent.Started(running, at));
        }

        Assert.True(await StartAsync(Now.AddSeconds(1)));
        Assert.False(await StartAsync(Now.AddSeconds(2)));

        // Another server recovers the run. Then the first server still reports the end that it saw.
        var started = await LoadAsync(leased);
        Assert.Equal(Now.AddSeconds(1), started.AttemptStartedAtUtc);
        var recoveredAtUtc = Now.AddMinutes(4);
        await CreateDispatcher(new RecordingAgentClient(), timeProvider: new FixedTimeProvider(recoveredAtUtc))
            .RunOnceAsync(CancellationToken.None);
        var late = started.Succeed("lease", Now.AddMinutes(2));
        Assert.False(
            await persist(
                started,
                late,
                FunctionMeterEvent.Completed(late, FunctionMeterOutcome.Succeeded, 1_000, Now.AddMinutes(2))));

        Assert.Equal(recoveredAtUtc, (await LoadAsync(leased)).CompletedAtUtc);
        var meters = await DbContext.FunctionMeterEvents
            .Find(FilterDefinition<FunctionMeterEvent>.Empty)
            .SortBy(meter => meter.Phase)
            .ToListAsync();
        Assert.Equal([Now.AddSeconds(1), recoveredAtUtc], meters.Select(meter => meter.OccurredAtUtc));
    }

    [Fact]
    public async Task Servers_share_the_due_runs_and_start_each_run_once()
    {
        var runs = new List<FunctionInvocation>();
        for (var index = 0; index < 5; index++)
        {
            var subject = CreateSubjectOfAnotherTenant($"tenant-{index}");
            var run = CreateInvocation(subject);
            await InsertAsync(subject, run);
            runs.Add(run);
        }

        var agents = new[] { new GatedAgent(), new GatedAgent() };
        foreach (var agent in agents)
            agent.Hold([.. runs]);
        var dispatchers = agents.Select(agent => CreateDispatcher(agent.Client, options: Places(3))).ToArray();

        await Task.WhenAll(dispatchers.Select(dispatcher => Task.Run(() => SweepAsync(dispatcher))));

        var stored = await Task.WhenAll(runs.Select(LoadAsync));
        Assert.All(stored, run => Assert.Equal(FunctionInvocationState.Dispatching, run.State));
        Assert.Equal([2, 3], stored.CountBy(run => run.Lease!.OwnerId).Select(owner => owner.Value).Order());
        foreach (var agent in agents)
            agent.ReleaseAll();
        await Task.WhenAll(dispatchers.Select(dispatcher => dispatcher.WaitForRunsAsync()));
        var attempts = agents.SelectMany(agent => agent.Client.ReserveRequests)
            .Select(request => request.Attempt.InvocationId)
            .ToArray();
        Assert.Equal(runs.Select(run => run.Id).Order(), attempts.Order());
    }

    [Fact]
    public async Task Run_that_ends_during_a_sweep_gives_its_place_to_the_next_sweep()
    {
        var runs = new List<FunctionInvocation>();
        for (var index = 0; index < 3; index++)
        {
            var subject = CreateSubjectOfAnotherTenant($"tenant-{index}");
            var run = Assert.Single(CreateDueRuns(subject, 1, Now.AddHours(index - 10)));
            await InsertAsync(subject, run);
            runs.Add(run);
        }

        var claims = 0;
        var dispatcher = CreateDispatcher(
            new RecordingAgentClient(),
            options: Places(2),
            beforeClaim: () => ++claims == 2 ? EndOf(runs[0]) : Task.CompletedTask);

        await SweepAsync(dispatcher);
        await dispatcher.WaitForRunsAsync();
        Assert.Equal(FunctionInvocationState.Succeeded, (await LoadAsync(runs[1])).State);
        Assert.Equal(FunctionInvocationState.Pending, (await LoadAsync(runs[2])).State);

        await dispatcher.RunOnceAsync(CancellationToken.None);
        Assert.Equal(FunctionInvocationState.Succeeded, (await LoadAsync(runs[2])).State);
    }

    [Fact]
    public async Task Run_that_fails_unexpectedly_is_logged_and_gives_its_place_back()
    {
        var subject = CreateSubject();
        var runs = CreateDueRuns(subject, 2);
        await InsertAsync(subject, runs);
        var agent = new GatedAgent();
        agent.Fail(runs[0], new InvalidOperationException("Unexpected."));
        var logger = new ErrorLogger();
        var dispatcher = CreateDispatcher(agent.Client, options: Places(1), logger: logger);

        await dispatcher.RunOnceAsync(CancellationToken.None);
        await dispatcher.RunOnceAsync(CancellationToken.None);

        Assert.Equal("Unexpected.", Assert.Single(logger.Errors).Message);
        Assert.Equal(FunctionInvocationState.Dispatching, (await LoadAsync(runs[0])).State);
        Assert.Equal(FunctionInvocationState.Succeeded, (await LoadAsync(runs[1])).State);
    }

    [Fact]
    public async Task Failed_recovery_of_one_run_does_not_stop_the_sweep()
    {
        var subject = CreateSubject();
        var runs = CreateDueRuns(subject, 3);
        var broken = runs[0].AcquireDispatchLease("stopped-server", "1", Now.AddMinutes(-20), Now.AddMinutes(-4));
        var expired = runs[1].AcquireDispatchLease("stopped-server", "2", Now.AddMinutes(-20), Now.AddMinutes(-4));
        await InsertAsync(subject, broken, expired, runs[2]);
        var logger = new ErrorLogger();

        await CreateDispatcher(
                new RecordingAgentClient(),
                logger: logger,
                beforePersist: run => run.Id == broken.Id
                    ? throw new InvalidOperationException("Unexpected.")
                    : Task.CompletedTask)
            .RunOnceAsync(CancellationToken.None);

        Assert.Equal("Unexpected.", Assert.Single(logger.Errors).Message);
        Assert.Equal("1", (await LoadAsync(broken)).Lease?.Token);
        Assert.Equal(FunctionInvocationState.Succeeded, (await LoadAsync(expired)).State);
        Assert.Equal(FunctionInvocationState.Succeeded, (await LoadAsync(runs[2])).State);
    }

    [Fact]
    public async Task Stopped_server_leaves_a_cancelled_run_to_the_recovery()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject);
        await InsertAsync(subject, invocation);
        var agent = new RecordingAgentClient { BlockReservationUntilCancellation = true };
        var dispatcher = CreateDispatcher(agent);
        using var stopping = new CancellationTokenSource();
        await dispatcher.StartDueRunsAsync(stopping.Token);

        await stopping.CancelAsync();
        await dispatcher.WaitForRunsAsync().WaitAsync(Patience);

        var stopped = await LoadAsync(invocation);
        Assert.Equal(FunctionInvocationState.Dispatching, stopped.State);
        var afterTheLease = new FixedTimeProvider(stopped.Lease!.ExpiresAtUtc);
        await CreateDispatcher(new RecordingAgentClient(), timeProvider: afterTheLease)
            .RunOnceAsync(CancellationToken.None);
        Assert.Equal(2, (await LoadAsync(invocation)).AttemptNumber);
    }

    [Fact]
    public async Task Cancelled_transition_leaves_no_open_transaction()
    {
        var subject = CreateSubject();
        var invocation = CreateInvocation(subject).AcquireDispatchLease("server", "lease", Now, Now.AddMinutes(16));
        await InsertAsync(subject, invocation);
        using var stopping = new CancellationTokenSource();
        // The server stops just after the first command of the transaction.
        using var client = MongoCommandTrigger.CreateClient(
            fixture.ConnectionString,
            succeeded: command =>
            {
                if (command == "update")
                    stopping.Cancel();
            });
        var invocations = DbContext.FunctionInvocations.CollectionNamespace;
        var meterEvents = DbContext.FunctionMeterEvents.CollectionNamespace;
        var persist = new MongoPersistFunctionInvocationTransition(
            new MongoRunTransaction(client),
            client.GetDatabase(invocations.DatabaseNamespace.DatabaseName)
                .GetCollection<FunctionInvocation>(invocations.CollectionName),
            client.GetDatabase(meterEvents.DatabaseNamespace.DatabaseName)
                .GetCollection<FunctionMeterEvent>(meterEvents.CollectionName));
        var running = invocation.MarkRunning("lease", Now);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => persist.InvokeAsync(
            invocation,
            running,
            FunctionMeterEvent.Started(running, Now),
            stopping.Token));

        await MongoCommandTrigger.AssertNoOpenTransactionAsync(Fixture.Client);
        Assert.Equal(FunctionInvocationState.Dispatching, (await LoadAsync(invocation)).State);
    }

    [Fact]
    public async Task Worker_stops_its_sweeps_first_and_then_waits_for_the_runs()
    {
        var dispatcher = new StubDispatcher();
        var clock = new SweepClock();
        using var worker = new FunctionInvocationDispatcherWorker(
            dispatcher,
            new FunctionTimerOptions(),
            clock,
            NullLogger<FunctionInvocationDispatcherWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        await dispatcher.FirstSweep.Task.WaitAsync(Patience);

        var stop = worker.StopAsync(CancellationToken.None);
        await dispatcher.WaitStarted.Task.WaitAsync(Patience);
        clock.StartNextSweep();

        Assert.False(stop.IsCompleted);
        dispatcher.RunsEnded.SetResult();
        await stop.WaitAsync(Patience);
        Assert.Equal(1, dispatcher.Sweeps);
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, TaskCompletionSource> ended = new(StringComparer.Ordinal);

    private static FunctionTimerOptions Places(int count) => new() { BatchSize = count };

    /// <summary>A sweep must return while its runs are still going.</summary>
    private static Task SweepAsync(FunctionInvocationDispatcher dispatcher) =>
        dispatcher.StartDueRunsAsync(CancellationToken.None).WaitAsync(Patience);

    /// <summary>Completes when a dispatcher of this test has stored the end of the run.</summary>
    private Task EndOf(FunctionInvocation run) => Signal(ended, run.Id).Task.WaitAsync(Patience);

    private static TaskCompletionSource Signal(
        ConcurrentDictionary<string, TaskCompletionSource> signals,
        string invocationId) => signals.GetOrAdd(
        invocationId,
        _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    private static FunctionTimerOptions DeadlineTestOptions() => new()
    {
        BatchSize = 10,
        DispatchLeaseSeconds = 180,
        ExecutionTimeoutSeconds = 1,
    };

    private Task AggregateUsageAsync(TimeProvider time) => new FunctionUsageAggregator(
        new MongoLoadUnaggregatedFunctionMeterEvents(DbContext.FunctionMeterEvents, time).InvokeAsync,
        new MongoAggregateFunctionMeterEvent(
            new MongoRunTransaction(Fixture.Client),
            DbContext.FunctionMeterEvents,
            DbContext.FunctionUsageBuckets,
            time).InvokeAsync,
        new MongoPostponeFunctionMeterEvent(DbContext.FunctionMeterEvents, time).InvokeAsync,
        new FunctionTimerOptions(),
        NullLogger<FunctionUsageAggregator>.Instance).RunOnceAsync(CancellationToken.None);

    private FunctionInvocationDispatcher CreateDispatcher(
        RecordingAgentClient agent,
        IReadOnlyList<FunctionEndpoint>? endpoints = null,
        RecordingAdmissionCoordinator? admission = null,
        FunctionTimerOptions? options = null,
        TimeProvider? timeProvider = null,
        IFunctionRevisionActivator? activator = null,
        IFunctionResourcePlacementResolver? placementResolver = null,
        ILogger<FunctionInvocationDispatcher>? logger = null,
        Func<Task>? beforeClaim = null,
        Func<FunctionInvocation, Task>? beforePersist = null)
    {
        var snapshot = new FunctionEndpointSnapshot(
            new FunctionServiceKey("507f1f77bcf86cd799439093", "pole-tenant-rg", "function-cleanup-agent"),
            (endpoints ?? [FirstEndpoint]).ToImmutableArray(),
            Now);
        var time = timeProvider ?? new FixedTimeProvider(Now);
        var claim = new MongoClaimNextFunctionInvocation(DbContext.FunctionInvocations, time);
        var persist = new MongoPersistFunctionInvocationTransition(
            new MongoRunTransaction(Fixture.Client),
            DbContext.FunctionInvocations,
            DbContext.FunctionMeterEvents);
        return new FunctionInvocationDispatcher(
            new MongoLoadExpiredFunctionInvocations(DbContext.FunctionInvocations).InvokeAsync,
            async (
                ownerId, leaseSeconds,
                excludedTenantIds, cancellationToken) =>
            {
                if (beforeClaim is not null)
                    await beforeClaim();
                return await claim.InvokeAsync(ownerId, leaseSeconds, excludedTenantIds, cancellationToken);
            },
            new MongoLoadFunctionInvocationDispatchSubject(DbContext.FunctionApps, DbContext.FunctionRevisions, time)
                .InvokeAsync,
            async (
                current, next,
                meter, cancellationToken) =>
            {
                if (beforePersist is not null)
                    await beforePersist(current);
                var persisted = await persist.InvokeAsync(current, next, meter, cancellationToken);
                if (persisted && next.State.IsTerminal())
                    Signal(ended, next.Id).TrySetResult();
                return persisted;
            },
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
            logger ?? NullLogger<FunctionInvocationDispatcher>.Instance);
    }

    private static FunctionResourcePlacementResolver PlacementResolver(
        FunctionSubject subject,
        ResourceDeploymentStatus status,
        bool keepsServingWithoutAnswer) => new((request, _) =>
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
                ServesAppliedGeneration: false,
                keepsServingWithoutAnswer)));

    private Task<FunctionInvocation> LoadAsync(FunctionInvocation invocation) => DbContext.FunctionInvocations
        .Find(candidate => candidate.Id == invocation.Id)
        .SingleAsync();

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

    private static RecordingAgentClient CreateFailingAgent(
        DateTimeOffset completedAtUtc,
        Action? run = null,
        FunctionAttemptFailure? failure = null) => new()
    {
        ObserveHandler = (endpoint, attemptId) =>
        {
            run?.Invoke();
            return Task.FromResult(
                new FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>(
                    HttpStatusCode.OK,
                    new FunctionAttemptStatusResponse(
                        endpoint.TargetUid!,
                        completedAtUtc,
                        new CompletedFunctionAttemptStatus(
                            attemptId,
                            Now,
                            completedAtUtc,
                            FunctionAttemptOutcome.RetryableFailure,
                            Result: null,
                            Failure: failure ?? new FunctionAttemptFailure(
                                "dependency_busy",
                                "Try again.",
                                FunctionFailureOrigin.User))),
                    Error: null));
        },
    };

    /// <summary>An agent that runs an attempt to its end and reports these times for it.</summary>
    private static RecordingAgentClient CreateSucceedingAgent(
        DateTimeOffset startedAtUtc,
        DateTimeOffset completedAtUtc,
        Action? run = null) => new()
    {
        StartedAtUtc = startedAtUtc,
        ObserveHandler = (endpoint, attemptId) =>
        {
            run?.Invoke();
            return Task.FromResult(
                new FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>(
                    HttpStatusCode.OK,
                    new FunctionAttemptStatusResponse(
                        endpoint.TargetUid!,
                        completedAtUtc,
                        new CompletedFunctionAttemptStatus(
                            attemptId,
                            startedAtUtc,
                            completedAtUtc,
                            FunctionAttemptOutcome.Succeeded,
                            new TimerFunctionInvocationResult(),
                            Failure: null)),
                    Error: null));
        },
    };

    private async Task InsertAsync(FunctionSubject subject, params FunctionInvocation[] invocations)
    {
        await DbContext.FunctionApps.InsertOneAsync(subject.App);
        await DbContext.FunctionRevisions.InsertOneAsync(subject.Revision);
        await DbContext.FunctionInvocations.InsertManyAsync(invocations);
    }

    private Task<long> CountClaimedAsync(FunctionSubject subject) =>
        DbContext.FunctionInvocations.CountDocumentsAsync(run =>
            run.TenantId == subject.App.TenantId && run.State == FunctionInvocationState.Dispatching);

    /// <summary>Runs that have never been tried, the oldest first.</summary>
    private static FunctionInvocation[] CreateDueRuns(
        FunctionSubject subject,
        int count,
        DateTimeOffset? firstCreatedAtUtc = null)
    {
        var first = firstCreatedAtUtc ?? Now.AddHours(-1);
        return Enumerable.Range(0, count)
            .Select(index => FunctionInvocation.CreateTimer(
                subject.App.TenantId,
                subject.App.Id,
                subject.Revision.Id,
                subject.Trigger.TriggerId,
                "cleanup",
                subject.Trigger.ScheduleVersion,
                first.AddSeconds(index),
                subject.Trigger.Retry,
                first.AddSeconds(index)))
            .ToArray();
    }

    private FunctionSubject CreateSubjectOfAnotherTenant(string name)
    {
        var subject = CreateSubject();
        var tenantId = ObjectId.GenerateNewId().ToString();
        return subject with
        {
            App = subject.App with { TenantId = tenantId, NormalizedName = name, Name = name },
            Revision = subject.Revision with { TenantId = tenantId },
        };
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

    private static FunctionTimerState CreateTimer(FunctionSubject subject) => FunctionTimerState.Create(
        subject.App.TenantId,
        subject.App.Id,
        subject.Revision.Id,
        subject.Trigger.TriggerId,
        "cleanup",
        subject.Trigger.Cron,
        subject.Trigger.ScheduleVersion,
        subject.Trigger.ConcurrencyPolicy,
        subject.Trigger.MisfirePolicy,
        subject.Trigger.Retry,
        Now.AddMinutes(1),
        Now.AddMinutes(-1));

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
            ],
            InternetAccess: false);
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
                "507f1f77bcf86cd799439044",
                ResourceDeploymentTestData.ContractCompute(app.Placement.DeploymentTargetId)));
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
            lock (AcquireRequests)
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
            lock (ReleaseRequests)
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
            lock (ReserveRequests)
            {
                ReservedEndpoints.Add(endpoint);
                ReserveRequests.Add(request);
            }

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
            lock (ExecuteRequests)
            {
                ExecutedEndpoints.Add(endpoint);
                ExecuteRequests.Add(request);
            }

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
            lock (ObservedEndpoints)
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

    /// <summary>Stands still until a test moves it, both the date and the measurement of a duration.</summary>
    private sealed class FixedTimeProvider(
        DateTimeOffset now
    ) : TimeProvider
    {
        private DateTimeOffset utcNow = now;
        private TimeSpan elapsed = TimeSpan.Zero;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => utcNow;

        public override long GetTimestamp() => elapsed.Ticks;

        public void Advance(TimeSpan time)
        {
            utcNow += time;
            elapsed += time;
        }

        /// <summary>Corrects the date, as a time server does. The measurement of a duration goes on.</summary>
        public void CorrectDate(TimeSpan correction) => utcNow += correction;
    }

    /// <summary>An agent that holds or fails the chosen runs when it is asked to reserve an attempt.</summary>
    private sealed class GatedAgent
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> gates = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, TaskCompletionSource> starts = new(StringComparer.Ordinal);

        public GatedAgent()
        {
            Client = new RecordingAgentClient
            {
                ReserveHandler = async (_, request) =>
                {
                    Signal(starts, request.Attempt.InvocationId).TrySetResult();
                    if (gates.TryGetValue(request.Attempt.InvocationId, out var gate))
                        await gate.Task;
                    return new FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>(
                        HttpStatusCode.OK,
                        new ReserveFunctionAttemptResponse(
                            request.Attempt.AttemptId,
                            "reservation-token",
                            Now,
                            Now.AddSeconds(5),
                            IsReplay: false),
                        Error: null);
                },
            };
        }

        public RecordingAgentClient Client { get; }

        public void Hold(params FunctionInvocation[] runs)
        {
            foreach (var run in runs)
                Signal(gates, run.Id);
        }

        public void Fail(FunctionInvocation run, Exception exception) => Signal(gates, run.Id).SetException(exception);

        public void ReleaseAll()
        {
            foreach (var gate in gates.Values)
                gate.TrySetResult();
        }

        public Task StartOf(FunctionInvocation run) => Signal(starts, run.Id).Task.WaitAsync(Patience);
    }

    /// <summary>Starts a sweep of the worker when the test asks for it, without real time.</summary>
    private sealed class SweepClock : TimeProvider
    {
        private Action? tick;

        public void StartNextSweep() => tick?.Invoke();

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            tick = () => callback(state);
            return new SilentTimer();
        }

        private sealed class SilentTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class StubDispatcher : IFunctionInvocationDispatcher
    {
        public int Sweeps { get; private set; }

        public TaskCompletionSource FirstSweep { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource WaitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource RunsEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartDueRunsAsync(CancellationToken cancellationToken)
        {
            Sweeps++;
            FirstSweep.TrySetResult();
            return Task.CompletedTask;
        }

        public Task WaitForRunsAsync()
        {
            WaitStarted.TrySetResult();
            return RunsEnded.Task;
        }
    }

    private sealed class ErrorLogger : ILogger<FunctionInvocationDispatcher>
    {
        public ConcurrentQueue<Exception> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error && exception is not null)
                Errors.Enqueue(exception);
        }
    }
}

file static class FunctionInvocationDispatcherTestExtensions
{
    /// <summary>One sweep and all runs that it started.</summary>
    public static async Task RunOnceAsync(
        this FunctionInvocationDispatcher dispatcher,
        CancellationToken cancellationToken)
    {
        await dispatcher.StartDueRunsAsync(cancellationToken);
        await dispatcher.WaitForRunsAsync();
    }
}
