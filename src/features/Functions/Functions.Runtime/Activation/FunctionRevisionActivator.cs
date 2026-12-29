// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Kubernetes;

namespace Pole.Features.Functions.Runtime.Activation;

public interface IFunctionRevisionActivator
{
    Task<FunctionRevisionActivationOutcome> EnsureActiveAsync(
        FunctionRevisionInKubernetes subject,
        CancellationToken cancellationToken = default,
        bool forceScaleFence = false);
}

public union FunctionRevisionActivationOutcome(FunctionEndpointSnapshot, FunctionRevisionActivationError);

public sealed class FunctionRevisionActivator(
    IFunctionEndpointRegistry endpointRegistry,
    IFunctionActivationCoordinator coordinator,
    IFunctionRevisionKubernetesManager kubernetesManager,
    TimeProvider timeProvider
) : IFunctionRevisionActivator
{
    private static readonly TimeSpan WaitCheckTimeout = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<string, Task<FunctionRevisionActivationOutcome>> activations
        = new(StringComparer.Ordinal);

    public async Task<FunctionRevisionActivationOutcome> EnsureActiveAsync(
        FunctionRevisionInKubernetes subject,
        CancellationToken cancellationToken = default,
        bool forceScaleFence = false)
    {
        var app = subject.App;
        var revision = subject.Revision;
        var service = new FunctionServiceKey(
            subject.Placement.DeploymentTargetId,
            subject.Namespace,
            subject.ServiceName);
        var current = endpointRegistry.GetSnapshot(service);
        if (current.HasReadyEndpoints && !forceScaleFence)
            return current;

        var activationKey = $"{app.TenantId}/{app.Id}/{revision.Id}";
        var activation = activations.GetOrAdd(
            activationKey,
            _ => ActivateCoreAsync(
                new FunctionRevisionCoordinationKey(app.TenantId, app.Id, revision.Id),
                subject,
                service));
        _ = activation.ContinueWith(
            (_, state) =>
            {
                var (owner, key, expected)
                    = ((FunctionRevisionActivator, string, Task<FunctionRevisionActivationOutcome>))state!;
                owner.activations.TryRemove(
                    new KeyValuePair<string, Task<FunctionRevisionActivationOutcome>>(key, expected));
            },
            (this, activationKey, activation),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return await activation.WaitAsync(cancellationToken);
    }

    private async Task<FunctionRevisionActivationOutcome> ActivateCoreAsync(
        FunctionRevisionCoordinationKey key,
        FunctionRevisionInKubernetes subject,
        FunctionServiceKey service)
    {
        var desiredReplicas = Math.Clamp(
            Math.Max(subject.Revision.Spec.Scaling.MinInstances, 1),
            1,
            subject.Revision.Spec.Scaling.MaxInstances);
        var timeout = TimeSpan.FromSeconds(subject.Revision.Spec.Scaling.ActivationTimeoutSeconds);
        using var timeoutCancellation = new CancellationTokenSource(timeout, timeProvider);
        var operationId = Guid.NewGuid().ToString("N");
        try
        {
            // Read before the decision: a write that lands in between makes this start the older one.
            FunctionReplicaStateOutcome read;
            try
            {
                read = await kubernetesManager.ReadReplicaStateAsync(subject, timeoutCancellation.Token);
            }
            catch (OperationCanceledException exception) when (timeoutCancellation.IsCancellationRequested)
            {
                read = FunctionRevisionKubernetesFailures.Classify("Unable to read the Function revision", exception);
            }

            if (read is FunctionRevisionKubernetesOperationError readFailure)
                return new FunctionRevisionActivationError(new FunctionActivationScaleRejected(readFailure));
            var observed = (FunctionReplicaState)read.Value;

            while (!timeoutCancellation.IsCancellationRequested)
            {
                var decision = await coordinator.BeginActivationAsync(
                    key,
                    new FunctionActivationBeginRequest(
                        operationId,
                        desiredReplicas,
                        observed.CoordinationGeneration,
                        Math.Min(observed.Desired, subject.Revision.Spec.Scaling.MaxInstances)),
                    timeoutCancellation.Token);
                if (decision.Kind == FunctionActivationBeginDecisionKind.Busy)
                {
                    await Task.Delay(
                        TimeSpan.FromMilliseconds(Math.Clamp(decision.RetryAfterMilliseconds, 25, 250)),
                        timeProvider,
                        timeoutCancellation.Token);
                    continue;
                }

                if (decision.Kind == FunctionActivationBeginDecisionKind.Rejected)
                    return new FunctionRevisionActivationError(
                        new FunctionActivationCoordinatorRejected(
                            decision.Rejection == FunctionActivationRejection.GenerationOutOfRange
                                ? "The scale generation on the Function revision Deployment is too high to continue from."
                                : "Function revision activation was rejected by the coordinator."));

                if (decision.Kind == FunctionActivationBeginDecisionKind.Granted)
                {
                    if (decision.Lease is not { } lease)
                        return new FunctionRevisionActivationError(
                            new FunctionActivationCoordinatorUnavailable(
                                "Function revision activation returned an invalid coordination lease."));

                    FunctionRevisionKubernetesMutationOutcome scaled;
                    try
                    {
                        scaled = await kubernetesManager.ScaleAsync(
                            subject,
                            lease.DesiredReplicas,
                            lease.Generation,
                            timeoutCancellation.Token);
                    }
                    catch (OperationCanceledException exception) when (timeoutCancellation.IsCancellationRequested)
                    {
                        // Not a revision that started too slowly: Kubernetes never confirmed the scale.
                        scaled = FunctionRevisionKubernetesFailures.Classify(
                            "Unable to scale the Function revision",
                            exception);
                    }

                    if (scaled is FunctionRevisionKubernetesOperationError scaleFailure)
                        return new FunctionRevisionActivationError(new FunctionActivationScaleRejected(scaleFailure));

                    await coordinator.CompleteActivationAsync(
                        key,
                        new FunctionActivationCompleteRequest(
                            lease.LeaseId,
                            lease.Generation,
                            FunctionCoordinationCompletionOutcome.Applied),
                        timeoutCancellation.Token);
                }

                break;
            }
        }
        catch (OperationCanceledException) when (timeoutCancellation.IsCancellationRequested)
        {
            return ActivationTimeout(timeout);
        }
        catch (Exception)
        {
            return new FunctionRevisionActivationError(
                new FunctionActivationCoordinatorUnavailable("Function revision coordination is unavailable."));
        }

        var deadline = timeProvider.GetUtcNow() + timeout;
        while (timeProvider.GetUtcNow() < deadline)
        {
            var snapshot = endpointRegistry.GetSnapshot(service);
            if (snapshot.HasReadyEndpoints)
                return snapshot;
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), timeProvider, timeoutCancellation.Token);
            }
            catch (OperationCanceledException) when (timeoutCancellation.IsCancellationRequested)
            {
                return await NotReadyInTimeAsync(subject, timeout);
            }
        }

        return await NotReadyInTimeAsync(subject, timeout);
    }

    /// <summary>
    ///     The time limit covers the wait for the network policy, so a short limit can end during it. The limit itself is
    ///     not extended; only the question why the instance is not ready may take a moment.
    /// </summary>
    private async Task<FunctionRevisionActivationError> NotReadyInTimeAsync(
        FunctionRevisionInKubernetes subject,
        TimeSpan timeout)
    {
        using var limit = new CancellationTokenSource(WaitCheckTimeout, timeProvider);
        return await kubernetesManager.IsWaitingForNetworkPolicyAsync(subject, limit.Token)
            ? new FunctionActivationTimedOut(
                $"{NotReadyMessage(timeout)} Its instance was still waiting for its network rules, which normally " +
                "takes a few seconds. Allow more time for the activation. If that does not help, ask your platform " +
                "administrator.")
            : ActivationTimeout(timeout);
    }

    private static FunctionRevisionActivationError ActivationTimeout(TimeSpan timeout) =>
        new FunctionActivationTimedOut(NotReadyMessage(timeout));

    private static string NotReadyMessage(TimeSpan timeout) =>
        $"Function revision did not become ready before the activation deadline ({timeout.TotalSeconds:0} seconds).";
}
