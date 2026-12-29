// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Endpoints;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;

namespace Pole.Tests.Integration.DeploymentTargets;

internal static class DeploymentTargetTestData
{
    public static DeploymentTarget AttestForTests(this DeploymentTarget target) => target.AttestNetworkPolicy(
        NetworkPolicyEnforcement.Supported,
        false,
        null,
        target.UpdatedAtUtc);

    public static DeploymentTargetWorkloadConfiguration CreateWorkloadConfiguration(
        string ingressClassName = "traefik",
        string clusterIssuerName = "letsencrypt-prod") => DeploymentTargetWorkloadConfiguration.Create(
        DeploymentTargetIngressConfiguration.Create(ingressClassName, clusterIssuerName),
        DeploymentTargetNetworkSources.None);

    public static DeploymentTargetWorkloadConfigurationRequestBody CreateWorkloadConfigurationBody(
        string ingressClassName = "traefik",
        string clusterIssuerName = "letsencrypt-prod") => new(
        new DeploymentTargetIngressConfigurationRequestBody(ingressClassName, clusterIssuerName),
        new DeploymentTargetNetworkSourcesRequestBody([]),
        new DeploymentTargetNetworkDestinationsRequestBody([]));

    public static DeploymentTargetWorkloadConfigurationRequestBody ToRequestBody(
        this DeploymentTargetWorkloadConfigurationDto configuration) => new(
        configuration.Ingress is { } ingress
            ? new DeploymentTargetIngressConfigurationRequestBody(ingress.IngressClassName, ingress.ClusterIssuerName)
            : null,
        configuration.NetworkSources.ToRequestBody(),
        configuration.NetworkDestinations.ToRequestBody());

    public static DeploymentTargetWorkloadConfigurationRequestBody ToRequestBody(
        this DeploymentTargetWorkloadConfiguration configuration) => new(
        configuration.Ingress is { } ingress
            ? new DeploymentTargetIngressConfigurationRequestBody(ingress.IngressClassName, ingress.ClusterIssuerName)
            : null,
        configuration.NetworkSources.ToRequestBody(),
        configuration.NetworkDestinations.ToDto().ToRequestBody());

    public static DeploymentTargetNetworkDestinationsRequestBody ToRequestBody(
        this DeploymentTargetNetworkDestinationsDto destinations) => new(
        destinations.Entries.ToDictionary(
            entry => entry.Key,
            entry => (DeploymentTargetNetworkDestinationRequestBody)(entry.Value switch
            {
                DeploymentTargetPodNetworkDestinationDto pod => new DeploymentTargetPodNetworkDestinationRequestBody(
                    pod.Namespace,
                    pod.PodLabels.ToDictionary(label => label.Key, label => label.Value),
                    [.. pod.Ports]),
                DeploymentTargetCidrNetworkDestinationDto cidr => new DeploymentTargetCidrNetworkDestinationRequestBody(
                    [.. cidr.Cidrs],
                    [.. cidr.Ports]),
            }),
            StringComparer.Ordinal));

    public static DeploymentTargetNetworkSourcesRequestBody ToRequestBody(
        this DeploymentTargetNetworkSourcesDto sources) => new(
        sources.Entries.ToDictionary(entry => entry.Key, entry => entry.Value.ToRequestBody(), StringComparer.Ordinal));

    public static DeploymentTargetNetworkSourcesRequestBody
        ToRequestBody(this DeploymentTargetNetworkSources sources) => new(
        sources.Entries.ToDictionary(entry => entry.Key, entry => entry.Value.ToRequestBody(), StringComparer.Ordinal));

    private static DeploymentTargetNetworkSourceRequestBody ToRequestBody(
        this DeploymentTargetNetworkSourceDto source) => source switch
    {
        DeploymentTargetPodNetworkSourceDto pod => new DeploymentTargetPodNetworkSourceRequestBody(
            pod.Namespace,
            pod.PodLabels.ToDictionary(label => label.Key, label => label.Value)),
        DeploymentTargetCidrNetworkSourceDto cidr => new DeploymentTargetCidrNetworkSourceRequestBody(cidr.Cidr),
    };

    private static DeploymentTargetNetworkSourceRequestBody ToRequestBody(this DeploymentTargetNetworkSource source) =>
        source switch
        {
            DeploymentTargetPodNetworkSource pod => new DeploymentTargetPodNetworkSourceRequestBody(
                pod.Namespace,
                pod.PodLabels.ToDictionary(label => label.Key, label => label.Value)),
            DeploymentTargetCidrNetworkSource cidr => new DeploymentTargetCidrNetworkSourceRequestBody(cidr.Cidr),
        };
}
