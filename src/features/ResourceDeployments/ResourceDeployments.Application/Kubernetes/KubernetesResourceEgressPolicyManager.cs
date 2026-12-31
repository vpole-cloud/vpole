// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using k8s.Autorest;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Kubernetes;

/// <summary>Keeps the one policy that lets a deployment's pods reach each other and the platform addresses.</summary>
internal sealed class KubernetesResourceEgressPolicyManager(
    KubernetesResourcePolicyWriter writer,
    IKubernetesClientProvider kubernetesClientProvider,
    TimeProvider timeProvider
)
{
    private const int MaximumAddressReads = 4;
    private static readonly TimeSpan AddressReadPause = TimeSpan.FromSeconds(2);

    public async Task<ReconcileResourceEgressPolicyOutcome> InvokeAsync(
        ResourceEgressPolicyRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        IReadOnlyCollection<IPAddress> apiServer = [];
        if (request.Rules is { InternetAccess: true })
        {
            try
            {
                var kubernetes = await kubernetesClientProvider.GetAsync(
                    request.Identity.DeploymentTargetId,
                    cancellationToken);
                apiServer = await KubernetesApiServerAddresses.ReadAsync(kubernetes, cancellationToken);
                // A single API server that has just started can answer before it publishes its address. A failure would
                // stop the traffic of a function until the next retry.
                for (var read = 1; apiServer.Count == 0 && read < MaximumAddressReads; read++)
                {
                    await Task.Delay(AddressReadPause, timeProvider, cancellationToken);
                    apiServer = await KubernetesApiServerAddresses.ReadAsync(kubernetes, cancellationToken);
                }
            }
            catch (HttpOperationException exception) when (exception.Response?.StatusCode is HttpStatusCode.Forbidden)
            {
                return new ResourceEgressPolicyApiServerUnknown();
            }
            catch (Exception exception) when (exception is DeploymentTargetUnavailableException
                                                  or HttpOperationException or HttpRequestException or JsonException ||
                                              (exception is OperationCanceledException &&
                                                  !cancellationToken.IsCancellationRequested))
            {
                return new ResourceEgressPolicyNotApplied(
                    OwnershipConflict: false,
                    KubernetesAnswer.IsMissing(exception));
            }

            if (apiServer.Count == 0)
                return new ResourceEgressPolicyApiServerUnknown();
        }

        string? missing = null;
        var written = await writer.InvokeAsync(
            request.Identity,
            closing: request.Rules is null,
            (_, target) =>
            {
                var configured = target.WorkloadConfiguration.NetworkDestinations;
                missing = request.Rules?.RequiredDestinations.FirstOrDefault(name => configured.Get(name) is null);
                return new ResolvedResourcePolicy(
                    ResourceEgressPolicyManifestBuilder.Build(
                        request.Identity with
                        {
                            TargetWorkloadConfigurationRevision = target.WorkloadConfiguration.Revision,
                        },
                        request.Rules,
                        configured,
                        apiServer),
                    AllowsTraffic: request.Rules is not null);
            },
            cancellationToken);

        return written switch
        {
            ResourcePolicyWriteOutcome.Applied when missing is not null =>
                new ResourceEgressPolicyDestinationUnavailable(missing),
            ResourcePolicyWriteOutcome.Applied => new ResourceEgressPolicyApplied(),
            _ => new ResourceEgressPolicyNotApplied(
                written == ResourcePolicyWriteOutcome.OwnershipConflict,
                written == ResourcePolicyWriteOutcome.NoAnswer),
        };
    }
}
