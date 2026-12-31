// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pole.Features.Functions.Application.Runtime.Timers;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Activation;
using Pole.Features.Functions.Runtime.Agent;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Gateway;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Metering;
using Pole.Features.Functions.Runtime.Scaling;
using Pole.Functions.Protocol;

namespace Pole.Features.Functions.Runtime.Timers;

public interface IFunctionInvocationDispatcher
{
    /// <summary>
    ///     Recovers expired leases, starts due runs while this server has free places and returns without waiting for
    ///     the runs. Call it again only after it has returned. The token also cancels the runs that it starts.
    /// </summary>
    Task StartDueRunsAsync(CancellationToken cancellationToken);

    /// <summary>Waits until all started runs have ended. No sweep may run meanwhile.</summary>
    Task WaitForRunsAsync();
}

public sealed class FunctionInvocationDispatcher(
    LoadExpiredFunctionInvocations loadExpiredInvocations,
    ClaimNextFunctionInvocation claimNextInvocation,
    LoadFunctionInvocationDispatchSubject loadDispatchSubject,
    PersistFunctionInvocationTransition persistTransition,
    IFunctionEndpointRegistry endpointRegistry,
    IFunctionEndpointSelector endpointSelector,
    IFunctionResourcePlacementResolver placementResolver,
    IFunctionRevisionActivator activator,
    IFunctionAgentClient agentClient,
    IFunctionAdmissionCoordinator admissionCoordinator,
    FunctionTimerOptions options,
    FunctionGatewayOptions gatewayOptions,
    TimeProvider timeProvider,
    ILogger<FunctionInvocationDispatcher> logger
) : IFunctionInvocationDispatcher
{
    private static readonly TimeSpan MinimumRetryDelay = TimeSpan.FromSeconds(1);

    private readonly string ownerId = $"function-dispatcher-{Guid.NewGuid():N}";

    /// <summary>The runs that hold a place on this server.</summary>
    /// <remarks>
    ///     Only <see cref="StartDueRunsAsync" /> changes the list, and there is one sweep at a time. A run that ends
    ///     only completes its task, and the next sweep frees its place.
    /// </remarks>
    private readonly List<StartedRun> runs = [];

    /// <remarks>
    ///     A tenant may start another run only while it has fewer runs here than there are free places. So one tenant
    ///     gets at most half of the places, rounded up, and <c>m</c> tenants cannot take all of them while
    ///     <c>2^m - 1</c> is less than <see cref="FunctionTimerOptions.BatchSize" />. The tenants with the fewest runs
    ///     go first.
    /// </remarks>
    public async Task StartDueRunsAsync(CancellationToken cancellationToken)
    {
        // Places are freed only here. A refused run is due again soon, so a sweep that also reused the places of runs
        // that end meanwhile might never return.
        runs.RemoveAll(run => run.Task.IsCompleted);
        await RecoverExpiredAttemptsAsync(cancellationToken);

        var runsByTenant = runs.CountBy(run => run.TenantId).ToDictionary(StringComparer.Ordinal);
        // The tenants with at most this many runs may start another one now.
        var allowedRuns = 0;
        while (allowedRuns < options.BatchSize - runs.Count)
        {
            var excludedTenantIds = runsByTenant.Where(tenant => tenant.Value > allowedRuns)
                .Select(tenant => tenant.Key)
                .ToArray();
            var invocation = await claimNextInvocation(
                ownerId,
                options.DispatchLeaseSeconds,
                excludedTenantIds,
                cancellationToken);
            if (invocation is not null)
            {
                runs.Add(new StartedRun(invocation.TenantId, RunAsync(invocation, cancellationToken)));
                runsByTenant[invocation.TenantId] = runsByTenant.GetValueOrDefault(invocation.TenantId) + 1;
                continue;
            }

            if (excludedTenantIds.Length == 0)
                return;
            allowedRuns = excludedTenantIds.Min(tenantId => runsByTenant[tenantId]);
        }
    }

    public Task WaitForRunsAsync() => Task.WhenAll(runs.Select(run => run.Task));

    private async Task RecoverExpiredAttemptsAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var expired = await loadExpiredInvocations(now, options.BatchSize, cancellationToken);
        foreach (var invocation in expired)
        {
            try
            {
                await RecoverExpiredAttemptAsync(invocation, now, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(
                    exception,
                    "[function-invocation-recovery-failed] Failed to recover invocation {InvocationId}",
                    invocation.Id);
            }
        }
    }

    private async Task RecoverExpiredAttemptAsync(
        FunctionInvocation invocation,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var error = FunctionInvocationError.Create(
            "attempt_lease_expired",
            "The Function attempt outcome was ambiguous after its dispatch lease expired.",
            retryable: true);
        var recovered = invocation.RecoverExpiredAttempt(error, now, now);
        FunctionMeterEvent? meter = null;
        if (invocation.State == FunctionInvocationState.Running)
        {
            // The end of the attempt is unknown. It counts until the end of its lease and not until now, because all
            // servers may have been off for longer.
            var duration = (long)(invocation.Lease!.ExpiresAtUtc - invocation.AttemptStartedAtUtc!.Value)
                .TotalMilliseconds;
            meter = FunctionMeterEvent.Completed(
                recovered,
                recovered.State == FunctionInvocationState.RetryScheduled
                    ? FunctionMeterOutcome.RetryableFailure
                    : FunctionMeterOutcome.PlatformFailure,
                duration,
                now);
        }

        await SaveTransitionAsync(invocation, recovered, meter, cancellationToken);
    }

    /// <summary>Handles one claimed run to its end and never throws, so a failed run gives its place back.</summary>
    private async Task RunAsync(FunctionInvocation invocation, CancellationToken cancellationToken)
    {
        try
        {
            await DispatchAsync(invocation, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The server stops. The lease expires, and then the run is recovered.
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "[function-invocation-dispatch-failed] Failed to dispatch invocation {InvocationId}",
                invocation.Id);
        }
    }

    private async Task DispatchAsync(FunctionInvocation invocation, CancellationToken cancellationToken)
    {
        FunctionAdmissionLease? admissionLease = null;
        try
        {
            var dispatchSubject = await loadDispatchSubject(invocation, cancellationToken);
            if (dispatchSubject is null)
            {
                await CompleteFailureAsync(
                    invocation,
                    revision: null,
                    FunctionInvocationError.Create(
                        "revision_unavailable",
                        "The pinned Function revision is no longer available.",
                        retryable: false),
                    cancellationToken);
                return;
            }

            var app = dispatchSubject.App;
            var revision = dispatchSubject.Revision;

            var attemptId = CreateAttemptId(invocation.Id, invocation.AttemptNumber);
            var coordinationKey = new FunctionRevisionCoordinationKey(
                invocation.TenantId,
                invocation.FunctionAppId,
                invocation.RevisionId);
            FunctionAdmissionDecision admission;
            try
            {
                admission = await admissionCoordinator.AcquireAsync(
                    coordinationKey,
                    new FunctionAdmissionRequest(
                        $"timer:{attemptId}",
                        invocation.Id,
                        invocation.HandlerName,
                        FunctionAdmissionTriggerKind.Timer,
                        ReservedBytes: 0),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                await DeferDispatchAsync(
                    invocation,
                    FunctionInvocationError.Create(
                        "function_coordination_unavailable",
                        "Function invocation coordination is temporarily unavailable.",
                        retryable: true),
                    RetryDelay(invocation, revision),
                    cancellationToken);
                return;
            }

            if (admission.Kind != FunctionAdmissionDecisionKind.Granted || admission.Token is not { } admissionToken)
            {
                var scaleDownUnfinished = admission.Rejection == FunctionAdmissionRejection.ScaleDownUnfinished;
                var scaling = scaleDownUnfinished ||
                    admission.Rejection == FunctionAdmissionRejection.RevisionQuiescing;
                var retryDelay = scaleDownUnfinished ? MinimumRetryDelay :
                    admission.RetryAfterMilliseconds > 0 ? TimeSpan.FromMilliseconds(admission.RetryAfterMilliseconds) :
                    RetryDelay(invocation, revision);
                await DeferDispatchAsync(
                    invocation,
                    FunctionInvocationError.Create(
                        scaling ? "function_revision_scaling" : "function_admission_rejected",
                        scaling
                            ? "The Function revision is completing a scaling transition."
                            : "Function invocation admission was temporarily rejected.",
                        retryable: true),
                    retryDelay,
                    cancellationToken);
                return;
            }

            admissionLease = new FunctionAdmissionLease(
                admissionCoordinator,
                coordinationKey,
                admissionToken,
                timeProvider);
            using var admissionOwnership = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                admissionLease.LeaseLostToken);

            FunctionEndpointSnapshot snapshot;
            try
            {
                var renewedForActivation = await RenewDispatchLeaseAsync(invocation, admissionOwnership.Token);
                if (renewedForActivation is null)
                    return;
                invocation = renewedForActivation;

                var resolvedPlacement = await placementResolver.ResolveForServingAsync(
                    app,
                    cancellationToken: admissionOwnership.Token);
                if (resolvedPlacement is not FunctionResourcePlacement placement)
                {
                    await DeferForPlacementAsync(invocation, revision, cancellationToken);
                    return;
                }

                var subject = new FunctionRevisionInKubernetes(app, revision, placement);
                var service = new FunctionServiceKey(
                    placement.DeploymentTargetId,
                    subject.Namespace,
                    subject.ServiceName);
                snapshot = endpointRegistry.GetSnapshot(service);
                if (!snapshot.HasReadyEndpoints || admission.RequiresActivationFence)
                {
                    if (placement.RunningPodsOnly)
                    {
                        await DeferForPlacementAsync(invocation, revision, cancellationToken);
                        return;
                    }

                    var activation = await activator.EnsureActiveAsync(
                        subject,
                        admissionOwnership.Token,
                        forceScaleFence: admission.RequiresActivationFence);
                    if (activation is FunctionRevisionActivationError activationFailure)
                    {
                        var error = FunctionInvocationError.Create(
                                "activation_failed",
                                activationFailure.Message(),
                                retryable: true) with
                            {
                                Reason = activationFailure.Reason(),
                            };
                        if (activationFailure is FunctionActivationTimedOut)
                            await DeferUnansweredAsync(invocation, revision, error, cancellationToken);
                        else
                            await DeferDispatchAsync(
                                invocation,
                                error,
                                RetryDelay(invocation, revision),
                                cancellationToken);
                        return;
                    }

                    snapshot = (FunctionEndpointSnapshot)activation.Value;
                }

                var renewedForExecution = await RenewDispatchLeaseAsync(invocation, admissionOwnership.Token);
                if (renewedForExecution is null)
                    return;
                invocation = renewedForExecution;
            }
            catch (OperationCanceledException) when
                (admissionLease.IsLost && !cancellationToken.IsCancellationRequested)
            {
                await DeferDispatchForCoordinationLossAsync(invocation, revision, cancellationToken);
                return;
            }

            using var executionTimeout = new CancellationTokenSource(
                TimeSpan.FromSeconds(options.ExecutionTimeoutSeconds),
                timeProvider);
            using var executionDeadline = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                executionTimeout.Token,
                admissionLease.LeaseLostToken);
            var deadlineUtc = timeProvider.GetUtcNow().AddSeconds(options.ExecutionTimeoutSeconds);
            var identity = new FunctionAttemptIdentity(
                invocation.TenantId,
                invocation.FunctionAppId,
                invocation.RevisionId,
                invocation.HandlerName,
                FunctionTriggerKind.Timer,
                invocation.Id,
                attemptId,
                invocation.AttemptNumber);
            var reserve = new ReserveFunctionAttemptRequest(
                PoleFunctionProtocol.Version,
                identity,
                deadlineUtc,
                new FunctionInvocationTraceContext(null, null, invocation.Id));

            var refused = false;
            foreach (var endpoint in endpointSelector.Order(snapshot))
            {
                FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse> reservation;
                try
                {
                    reservation = await agentClient.ReserveAsync(
                        endpoint,
                        app,
                        revision,
                        reserve,
                        executionDeadline.Token);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (IsTransportFailure(exception) && admissionLease.IsLost &&
                                                  !cancellationToken.IsCancellationRequested)
                {
                    await DeferDispatchForCoordinationLossAsync(invocation, revision, cancellationToken);
                    return;
                }
                catch (Exception exception) when (IsTransportFailure(exception) &&
                                                  executionTimeout.IsCancellationRequested)
                {
                    await DeferUnansweredAsync(
                        invocation,
                        revision,
                        FunctionInvocationError.Create(
                            "execution_deadline_exceeded",
                            "The Function Timer attempt deadline elapsed before the Agent accepted it.",
                            retryable: true),
                        cancellationToken);
                    return;
                }
                catch (Exception exception) when (IsTransportFailure(exception) &&
                                                  !executionDeadline.IsCancellationRequested)
                {
                    continue;
                }

                if (!reservation.IsSuccess || reservation.StatusCode != HttpStatusCode.OK)
                {
                    if (IsCapacityRejection(reservation.Error))
                    {
                        refused = true;
                        continue;
                    }

                    var error = ToInvocationError(reservation.Error, "agent_reservation_failed");
                    if (error.Retryable)
                        await DeferDispatchAsync(
                            invocation,
                            error,
                            RetryDelay(invocation, revision),
                            cancellationToken);
                    else
                        await CompleteFailureAsync(invocation, revision, error, cancellationToken);
                    return;
                }

                if (reservation.Value is null ||
                    !string.Equals(reservation.Value.AttemptId, attemptId, StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(reservation.Value.ReservationToken))
                {
                    await DeferUnansweredAsync(
                        invocation,
                        revision,
                        FunctionInvocationError.Create(
                            "invalid_agent_response",
                            "The Function Agent returned an invalid reservation.",
                            retryable: true),
                        cancellationToken);
                    return;
                }

                if (admissionLease.IsLost)
                {
                    await DeferDispatchForCoordinationLossAsync(invocation, revision, cancellationToken);
                    return;
                }

                FunctionAgentProtocolResponse<StartFunctionAttemptResponse>? started = null;
                var executeSentTimestamp = timeProvider.GetTimestamp();
                try
                {
                    started = await agentClient.ExecuteAsync(
                        endpoint,
                        app,
                        revision,
                        attemptId,
                        new ExecuteFunctionAttemptRequest(
                            PoleFunctionProtocol.Version,
                            reservation.Value.ReservationToken,
                            new TimerFunctionInvocationPayload(
                                invocation.TriggerId,
                                invocation.ScheduleVersion,
                                invocation.Id,
                                invocation.ScheduledForUtc,
                                timeProvider.GetUtcNow(),
                                invocation.IsPastDue,
                                invocation.MissedOccurrenceCount)),
                        executionDeadline.Token);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (IsTransportFailure(exception) &&
                                                  (executionTimeout.IsCancellationRequested || admissionLease.IsLost))
                {
                    // Execute may have crossed the start boundary before the deadline or
                    // admission ownership was lost. Recovery must keep the attempt ambiguous.
                }
                catch (Exception exception) when (IsTransportFailure(exception) &&
                                                  !executionDeadline.IsCancellationRequested)
                {
                    // Execute may have reached the Agent. The same endpoint is the only safe
                    // reconciliation target; an expired durable lease will create a new attempt.
                }

                if (started is not null && (!started.IsSuccess || started.StatusCode != HttpStatusCode.Accepted))
                {
                    if (IsCapacityRejection(started.Error))
                    {
                        refused = true;
                        continue;
                    }

                    var error = ToInvocationError(started.Error, "agent_execution_failed");
                    if (error.Retryable)
                        await DeferDispatchAsync(
                            invocation,
                            error,
                            RetryDelay(invocation, revision),
                            cancellationToken);
                    else
                        await CompleteFailureAsync(invocation, revision, error, cancellationToken);
                    return;
                }

                if (started is null)
                {
                    await ReleaseAdmissionBestEffortAsync(admissionLease);
                    if (executionTimeout.IsCancellationRequested || admissionLease.IsLost)
                        return;
                    await ReconcileAmbiguousExecuteAsync(
                        invocation,
                        endpoint,
                        app,
                        revision,
                        attemptId,
                        deadlineUtc,
                        executeSentTimestamp,
                        executionDeadline.Token);
                    return;
                }

                var startedAtUtc = timeProvider.GetUtcNow();
                await ReleaseAdmissionBestEffortAsync(admissionLease);
                if (started.Value is null || !string.Equals(
                        started.Value.AttemptId,
                        attemptId,
                        StringComparison.Ordinal))
                {
                    // HTTP 202 means Execute may have crossed the user-code boundary even if
                    // its response body is malformed. Keep the durable lease ambiguous and
                    // reconcile only with the same Agent; never reroute this attempt.
                    await ReconcileAmbiguousExecuteAsync(
                        invocation,
                        endpoint,
                        app,
                        revision,
                        attemptId,
                        deadlineUtc,
                        executeSentTimestamp,
                        executionDeadline.Token);
                    return;
                }

                // The run and its usage records use the clock of the server. The clock of the pod can be wrong.
                var running = invocation.MarkRunning(invocation.Lease!.Token, startedAtUtc);
                if (!await SaveTransitionAsync(
                        invocation,
                        running,
                        FunctionMeterEvent.Started(running, startedAtUtc),
                        cancellationToken))
                    return;
                await ObserveAsync(
                    running,
                    endpoint,
                    app,
                    revision,
                    attemptId,
                    deadlineUtc,
                    executeSentTimestamp,
                    executionDeadline.Token);
                return;
            }

            var notAccepted = FunctionInvocationError.Create(
                PoleFunctionProtocolErrors.CapacityExhausted,
                "No Function Agent instance could accept the Timer invocation.",
                retryable: true);
            if (refused)
                await DeferDispatchAsync(invocation, notAccepted, RetryDelay(invocation, revision), cancellationToken);
            else
                await DeferUnansweredAsync(invocation, revision, notAccepted, cancellationToken);
        }
        finally
        {
            if (admissionLease is not null)
                await admissionLease.DisposeAsync();
        }
    }

    private async Task ReleaseAdmissionBestEffortAsync(FunctionAdmissionLease admission)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2), timeProvider);
        try
        {
            await admission.ReleaseAsync(timeout.Token);
        }
        catch
        {
            // Admission expiry is the crash/unavailability fallback. Once Execute can have
            // started, Agent status and the durable invocation become the demand sources.
        }
    }

    private async Task<FunctionInvocation?> RenewDispatchLeaseAsync(
        FunctionInvocation invocation,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var expiresAtUtc = now.AddSeconds(options.DispatchLeaseSeconds);
        if (invocation.Lease is null)
            return null;
        if (invocation.Lease.ExpiresAtUtc >= expiresAtUtc)
            return invocation;

        var renewed = invocation.RenewDispatchLease(invocation.Lease.Token, now, expiresAtUtc);
        return await SaveTransitionAsync(invocation, renewed, meter: null, cancellationToken) ? renewed : null;
    }

    private async Task DeferDispatchAsync(
        FunctionInvocation invocation,
        FunctionInvocationError error,
        TimeSpan retryDelay,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var deferred = invocation.DeferDispatch(
            invocation.Lease!.Token,
            now.Add(retryDelay > TimeSpan.Zero ? retryDelay : TimeSpan.FromSeconds(1)),
            error,
            now);
        await SaveTransitionAsync(invocation, deferred, meter: null, cancellationToken);
    }

    private Task DeferForPlacementAsync(
        FunctionInvocation invocation,
        FunctionRevision revision,
        CancellationToken cancellationToken) => DeferDispatchAsync(
        invocation,
        FunctionInvocationError.Create(
            "function_placement_unavailable",
            "The Function placement is temporarily unavailable.",
            retryable: true),
        RetryDelay(invocation, revision),
        cancellationToken);

    /// <summary>
    ///     No pod answered or became ready. Normally the run just waits. A revision that was replaced longer than the
    ///     drain limit ago may never answer, so there the try counts as an attempt and the retry policy ends the run.
    /// </summary>
    private Task DeferUnansweredAsync(
        FunctionInvocation invocation,
        FunctionRevision revision,
        FunctionInvocationError error,
        CancellationToken cancellationToken) =>
        FunctionDrainLimit.IsReached(revision, gatewayOptions, timeProvider.GetUtcNow())
            ? CompleteFailureAsync(invocation, revision, error, cancellationToken)
            : DeferDispatchAsync(invocation, error, RetryDelay(invocation, revision), cancellationToken);

    private Task DeferDispatchForCoordinationLossAsync(
        FunctionInvocation invocation,
        FunctionRevision revision,
        CancellationToken cancellationToken) => DeferDispatchAsync(
        invocation,
        FunctionInvocationError.Create(
            "function_coordination_lost",
            "Function invocation coordination ownership was lost before the Agent accepted the attempt.",
            retryable: true),
        RetryDelay(invocation, revision),
        cancellationToken);

    private async Task ReconcileAmbiguousExecuteAsync(
        FunctionInvocation invocation,
        FunctionEndpoint endpoint,
        FunctionApp app,
        FunctionRevision revision,
        string attemptId,
        DateTimeOffset deadlineUtc,
        long executeSentTimestamp,
        CancellationToken cancellationToken)
    {
        FunctionAgentProtocolResponse<FunctionAttemptStatusResponse> observation;
        try
        {
            observation = await agentClient.ObserveAsync(
                endpoint,
                app,
                revision,
                attemptId,
                waitUpToMilliseconds: 1000,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
            return;
        }

        if (!IsValidObservation(observation, endpoint, attemptId))
            return;
        if (observation.Value!.Status is not (StartedFunctionAttemptStatus or CompletedFunctionAttemptStatus))
            return;

        // Taken before the start is saved, because this status can already be the final one.
        var observedAtUtc = timeProvider.GetUtcNow();
        var seenByServer = timeProvider.GetElapsedTime(executeSentTimestamp);
        var running = invocation.MarkRunning(invocation.Lease!.Token, observedAtUtc);
        if (!await SaveTransitionAsync(
                invocation,
                running,
                FunctionMeterEvent.Started(running, observedAtUtc),
                cancellationToken))
            return;
        if (observation.Value.Status is CompletedFunctionAttemptStatus completed)
        {
            await CompleteObservedAsync(running, revision, completed, observedAtUtc, seenByServer, cancellationToken);
            return;
        }

        await ObserveAsync(
            running,
            endpoint,
            app,
            revision,
            attemptId,
            deadlineUtc,
            executeSentTimestamp,
            cancellationToken);
    }

    private async Task ObserveAsync(
        FunctionInvocation running,
        FunctionEndpoint endpoint,
        FunctionApp app,
        FunctionRevision revision,
        string attemptId,
        DateTimeOffset deadlineUtc,
        long executeSentTimestamp,
        CancellationToken cancellationToken)
    {
        while (timeProvider.GetUtcNow() < deadlineUtc)
        {
            FunctionAgentProtocolResponse<FunctionAttemptStatusResponse> observation;
            try
            {
                observation = await agentClient.ObserveAsync(
                    endpoint,
                    app,
                    revision,
                    attemptId,
                    waitUpToMilliseconds: 1000,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (IsTransportFailure(exception))
            {
                return;
            }

            if (!IsValidObservation(observation, endpoint, attemptId))
                return;
            if (observation.Value!.Status is not CompletedFunctionAttemptStatus completed)
            {
                if (observation.Value.Status is ExpiredFunctionAttemptStatus or UnknownFunctionAttemptStatus)
                    return;
                continue;
            }

            await CompleteObservedAsync(
                running,
                revision,
                completed,
                timeProvider.GetUtcNow(),
                timeProvider.GetElapsedTime(executeSentTimestamp),
                cancellationToken);
            return;
        }
    }

    private async Task CompleteObservedAsync(
        FunctionInvocation running,
        FunctionRevision revision,
        CompletedFunctionAttemptStatus completed,
        DateTimeOffset completedAtUtc,
        TimeSpan seenByServer,
        CancellationToken cancellationToken)
    {
        var duration = FunctionExecutionTime.InMilliseconds(completed, seenByServer);
        if (completed.Outcome == FunctionAttemptOutcome.Succeeded)
        {
            var succeeded = running.Succeed(running.Lease!.Token, completedAtUtc);
            await SaveTransitionAsync(
                running,
                succeeded,
                FunctionMeterEvent.Completed(succeeded, FunctionMeterOutcome.Succeeded, duration, completedAtUtc),
                cancellationToken);
            return;
        }

        var failure = FunctionInvocationError.Create(
            completed.Failure?.Code ?? completed.Outcome.ToString(),
            completed.Failure?.Message ?? "The Function Timer attempt failed.",
            completed.Outcome is FunctionAttemptOutcome.RetryableFailure or FunctionAttemptOutcome.TimedOut
                or FunctionAttemptOutcome.PlatformFailure);
        await CompleteFailureAsync(running, revision, failure, cancellationToken, completedAtUtc, duration);
    }

    private async Task CompleteFailureAsync(
        FunctionInvocation invocation,
        FunctionRevision? revision,
        FunctionInvocationError error,
        CancellationToken cancellationToken,
        DateTimeOffset? completedAtUtc = null,
        long executionDurationMilliseconds = 0)
    {
        var now = timeProvider.GetUtcNow();
        var endedAtUtc = completedAtUtc ?? now;
        FunctionInvocation completed;
        FunctionMeterOutcome outcome;
        if (error.Retryable && invocation.CanRetry)
        {
            completed = invocation.ScheduleRetry(
                invocation.Lease!.Token,
                now + RetryDelay(invocation, revision),
                error,
                now);
            outcome = FunctionMeterOutcome.RetryableFailure;
        }
        else
        {
            completed = invocation.Fail(invocation.Lease!.Token, error, endedAtUtc);
            outcome = error.Retryable ? FunctionMeterOutcome.PlatformFailure : FunctionMeterOutcome.PermanentFailure;
        }

        var meter = invocation.State == FunctionInvocationState.Running
            ? FunctionMeterEvent.Completed(completed, outcome, executionDurationMilliseconds, endedAtUtc)
            : null;
        await SaveTransitionAsync(invocation, completed, meter, cancellationToken);
    }

    private async Task<bool> SaveTransitionAsync(
        FunctionInvocation current,
        FunctionInvocation next,
        FunctionMeterEvent? meter,
        CancellationToken cancellationToken) => await persistTransition(current, next, meter, cancellationToken);

    /// <remarks>
    ///     A run of a replaced revision is due at the latest when the revision starts no more attempts. A claim from
    ///     then on fails it, so a long backoff does not keep the revision any longer.
    /// </remarks>
    private TimeSpan RetryDelay(FunctionInvocation invocation, FunctionRevision? revision)
    {
        var backoff = invocation.Retry.BackoffSeconds;
        var delay = backoff.Count == 0
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(backoff[Math.Min(invocation.AttemptNumber - 1, backoff.Count - 1)]);
        if (revision?.Status is DrainingFunctionRevisionStatus { DrainingSinceUtc: { } since })
        {
            var untilNoAttempts = since + FunctionRevision.TimerAttemptsWhileDraining - timeProvider.GetUtcNow();
            if (untilNoAttempts < delay)
                delay = untilNoAttempts;
        }

        return delay < MinimumRetryDelay ? MinimumRetryDelay : delay;
    }

    private static FunctionInvocationError ToInvocationError(FunctionProtocolError? error, string fallbackCode) =>
        FunctionInvocationError.Create(
            error?.Code ?? fallbackCode,
            error?.Message ?? "The Function Agent rejected the Timer invocation.",
            error?.Retryable ?? true);

    private static bool IsCapacityRejection(FunctionProtocolError? error) =>
        error?.Code is PoleFunctionProtocolErrors.CapacityExhausted or PoleFunctionProtocolErrors.AgentDraining;

    private static bool IsTransportFailure(Exception exception) =>
        exception is HttpRequestException or FunctionAgentProtocolException or OperationCanceledException;

    private static bool IsValidObservation(
        FunctionAgentProtocolResponse<FunctionAttemptStatusResponse> observation,
        FunctionEndpoint endpoint,
        string attemptId) => observation.IsSuccess && observation.StatusCode == HttpStatusCode.OK &&
        observation.Value?.Status is not null &&
        string.Equals(observation.Value.AgentInstanceId, endpoint.TargetUid, StringComparison.Ordinal) && string.Equals(
            observation.Value.Status.AttemptId,
            attemptId,
            StringComparison.Ordinal);

    private static string CreateAttemptId(string invocationId, int attemptNumber) => Convert
        .ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{invocationId}:{attemptNumber}")))
        .ToLowerInvariant();

    private sealed record StartedRun(
        string TenantId,
        Task Task
    );
}

public sealed class FunctionInvocationDispatcherWorker(
    IFunctionInvocationDispatcher dispatcher,
    FunctionTimerOptions options,
    TimeProvider timeProvider,
    ILogger<FunctionInvocationDispatcherWorker> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await SweepAsync(stoppingToken);
        }
        finally
        {
            // Stopping also cancels the runs. The host waits for them only until its own shutdown limit.
            await dispatcher.WaitForRunsAsync();
        }
    }

    private async Task SweepAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.SweepIntervalSeconds), timeProvider);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await dispatcher.StartDueRunsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "[function-invocation-dispatch-cycle-failed] Dispatch cycle failed");
            }

            if (!await timer.WaitForNextTickAsync(stoppingToken))
                break;
        }
    }
}
