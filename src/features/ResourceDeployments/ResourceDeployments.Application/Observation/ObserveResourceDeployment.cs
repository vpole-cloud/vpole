// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using k8s.Autorest;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Observation;

namespace Pole.Features.ResourceDeployments.Application.Observation;

public sealed class ObserveResourceDeployment(
    ResourceDeploymentObserverCatalog catalog,
    IServiceProvider services,
    TimeProvider clock,
    ResourceDeploymentSharedObservationReader shared,
    IObservationReadBudget reads
)
{
    public async Task<ResourceDeploymentObservationDto> InvokeAsync(
        ResourceDeployment deployment,
        CancellationToken cancellationToken) => await CompleteAsync(
        deployment,
        await BeginAsync(deployment, cancellationToken),
        true,
        cancellationToken);

    /// <summary>Finds a fresh shared snapshot, or pins the version that a live read continues from.</summary>
    internal Task<ObservationRead> BeginAsync(ResourceDeployment deployment, CancellationToken cancellationToken) =>
        shared.BeginAsync(deployment, cancellationToken);

    /// <summary>Answers from the snapshot, or reads the cluster within the shared budget.</summary>
    internal async Task<ResourceDeploymentObservationDto> CompleteAsync(
        ResourceDeployment deployment,
        ObservationRead read,
        bool withEvents,
        CancellationToken cancellationToken)
    {
        if (read is SharedObservationRead cached)
            return new ResourceDeploymentObservationDto(
                deployment.Id,
                deployment.Revision,
                deployment.DesiredGeneration,
                cached.Snapshot.CheckedAtUtc,
                cached.Snapshot.Observation)
            {
                ObservationVersion = cached.Snapshot.ObservationVersion,
            };
        var version = read switch
        {
            LiveObservationRead live => live.ObservationVersion,
            UnavailableObservationRead unavailable => unavailable.ObservationVersion,
            SharedObservationRead => throw new InvalidOperationException("Shared observation was already returned."),
        };
        WorkloadObservation observation;
        try
        {
            observation = read is UnavailableObservationRead unavailable
                ? new UnavailableWorkloadObservation(unavailable.Reason)
                : await reads.ReadAsync(
                    async token =>
                    {
                        var descriptor = catalog.Find(deployment.ResourceType);
                        if (descriptor is null)
                            return new UnavailableWorkloadObservation("Unsupported");
                        var observer
                            = (IResourceDeploymentObserver)services.GetRequiredService(descriptor.ObserverType);
                        var snapshot = deployment.ToReconciliationSnapshot();
                        return withEvents
                            ? await observer.ObserveAsync(snapshot, token)
                            : await observer.ObserveWithoutEventsAsync(snapshot, token);
                    },
                    cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            observation = new UnavailableWorkloadObservation("Timeout");
        }
        catch (DeploymentTargetUnavailableException)
        {
            observation = new UnavailableWorkloadObservation("TargetUnavailable");
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            observation = new UnavailableWorkloadObservation("NotFound");
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode is HttpStatusCode.Forbidden
                                                           or HttpStatusCode.Unauthorized)
        {
            observation = new UnavailableWorkloadObservation("Forbidden");
        }
        catch (HttpOperationException)
        {
            observation = new UnavailableWorkloadObservation("ClusterUnavailable");
        }
        catch (HttpRequestException)
        {
            observation = new UnavailableWorkloadObservation("ClusterUnavailable");
        }

        if (!await shared.IsCurrentAsync(deployment, (read as LiveObservationRead)?.Context, cancellationToken))
            observation = new UnavailableWorkloadObservation("Superseded");
        return new ResourceDeploymentObservationDto(
            deployment.Id,
            deployment.Revision,
            deployment.DesiredGeneration,
            clock.GetUtcNow().UtcDateTime,
            observation)
        {
            ObservationVersion = version,
        };
    }
}
