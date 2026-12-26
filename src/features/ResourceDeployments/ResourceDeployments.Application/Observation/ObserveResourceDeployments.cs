// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Observation;
using Pole.Workloads;

namespace Pole.Features.ResourceDeployments.Application.Observation;

/// <summary>
///     The places that all batches of this process share. A batch takes one before a place of the
///     <see cref="IObservationReadBudget" />, so the rest of that budget stays free for the pages of single resources.
/// </summary>
public sealed class ObservationBatchPlaces : IDisposable
{
    public const int Count = ObservationPolicy.ConcurrentReads / 2;

    private readonly SemaphoreSlim _places = new(Count);

    public void Dispose() => _places.Dispose();

    public async Task<T> UseAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
    {
        await _places.WaitAsync(cancellationToken);
        try
        {
            return await read();
        }
        finally
        {
            _places.Release();
        }
    }
}

/// <summary>
///     Observes several deployments for one page. Each deployment answers for itself: one that is slow, refused or
///     missing is unavailable with its reason and does not change the others.
/// </summary>
public sealed class ObserveResourceDeployments(
    ObserveResourceDeployment observe,
    ObservationBatchPlaces places,
    TimeProvider clock
)
{
    public const int MaximumDeployments = 50;

    /// <summary>The time of one live read, from the moment it has a place among the batches.</summary>
    public static readonly TimeSpan ItemTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The time of the whole batch. What is not finished then answers "Timeout".</summary>
    public static readonly TimeSpan BatchTimeout = TimeSpan.FromSeconds(10);

    public async Task<IReadOnlyList<ResourceDeploymentObservationDto>> InvokeAsync(
        IReadOnlyList<ResourceDeployment> deployments,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(deployments.Count, MaximumDeployments);
        using var deadline = new CancellationTokenSource(BatchTimeout, clock);
        using var batch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var answers = new ResourceDeploymentObservationDto[deployments.Count];
        var live = new List<(int Index, ObservationRead Read)>();

        // Snapshots need no place and no request to a cluster, so they answer before any live read can use the time.
        for (var index = 0; index < deployments.Count; index++)
        {
            ObservationRead read;
            try
            {
                read = await observe.BeginAsync(deployments[index], batch.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                answers[index] = TimedOut(deployments[index]);
                continue;
            }

            if (read is LiveObservationRead)
                live.Add((index, read));
            else
                answers[index] = await observe.CompleteAsync(deployments[index], read, false, cancellationToken);
        }

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = ObservationBatchPlaces.Count, CancellationToken = cancellationToken,
        };
        await Parallel.ForEachAsync(
            live,
            options,
            async (item, _) =>
            {
                var deployment = deployments[item.Index];
                try
                {
                    answers[item.Index] = await places.UseAsync(
                        () => ReadAsync(deployment, item.Read, batch.Token),
                        batch.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    answers[item.Index] = TimedOut(deployment);
                }
            });
        return answers.Select(WithoutEvents).ToArray();
    }

    private async Task<ResourceDeploymentObservationDto> ReadAsync(
        ResourceDeployment deployment,
        ObservationRead read,
        CancellationToken batchToken)
    {
        using var deadline = new CancellationTokenSource(ItemTimeout, clock);
        using var item = CancellationTokenSource.CreateLinkedTokenSource(batchToken, deadline.Token);
        return await observe.CompleteAsync(deployment, read, false, item.Token);
    }

    private ResourceDeploymentObservationDto TimedOut(ResourceDeployment deployment) => new(
        deployment.Id,
        deployment.Revision,
        deployment.DesiredGeneration,
        clock.GetUtcNow().UtcDateTime,
        new UnavailableWorkloadObservation("Timeout"));

    // A shared snapshot carries events. The answers look the same wherever they come from.
    private static ResourceDeploymentObservationDto WithoutEvents(ResourceDeploymentObservationDto answer) =>
        answer.Observation is ObservedWorkload workload
            ? answer with { Observation = workload.WithoutEvents() }
            : answer;
}
