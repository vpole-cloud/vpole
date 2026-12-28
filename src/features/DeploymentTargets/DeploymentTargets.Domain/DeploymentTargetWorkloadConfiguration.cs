// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson.Serialization.Attributes;
using Pole.Dns;

namespace Pole.Features.DeploymentTargets.Domain;

/// <param name="Revision">Rises with every change of this configuration.</param>
/// <param name="Ingress">Null when the cluster has no public access.</param>
/// <param name="NetworkSources">What may connect to workloads.</param>
/// <param name="NetworkDestinations">What workloads may connect to.</param>
/// <param name="EnforcedFromPodStart">
///     A platform administrator has confirmed that a policy is in effect before the first process of a pod starts. It
///     describes the network of the cluster, so it is kept apart from the evidence that ends with a credential. A
///     cluster stored without it is not confirmed.
/// </param>
public sealed record DeploymentTargetWorkloadConfiguration(
    long Revision,
    DeploymentTargetIngressConfiguration? Ingress,
    DeploymentTargetNetworkSources NetworkSources,
    DeploymentTargetNetworkDestinations NetworkDestinations,
    [property: BsonDefaultValue(false)] bool EnforcedFromPodStart
)
{
    public DeploymentTargetNetworkPolicy NetworkPolicy { get; init; } = DeploymentTargetNetworkPolicy.Unknown;

    public static DeploymentTargetWorkloadConfiguration Create(
        DeploymentTargetIngressConfiguration? ingress,
        DeploymentTargetNetworkSources networkSources,
        DeploymentTargetNetworkDestinations? networkDestinations = null) => new(
        Revision: 1,
        NormalizeIngress(ingress),
        networkSources.Validate(),
        (networkDestinations ?? DeploymentTargetNetworkDestinations.None).Validate(),
        EnforcedFromPodStart: false);

    public DeploymentTargetWorkloadConfiguration Reconfigure(
        DeploymentTargetIngressConfiguration? ingress,
        DeploymentTargetNetworkSources networkSources,
        DeploymentTargetNetworkDestinations networkDestinations)
    {
        var normalizedIngress = NormalizeIngress(ingress);
        networkSources.Validate();
        networkDestinations.Validate();
        return Equals(Ingress, normalizedIngress) && NetworkSources.EquivalentTo(networkSources) &&
            NetworkDestinations.EquivalentTo(networkDestinations)
                ? this
                : new DeploymentTargetWorkloadConfiguration(
                    checked(DeploymentTargetValueGuard.Positive(Revision, nameof(Revision)) + 1),
                    normalizedIngress,
                    networkSources,
                    networkDestinations,
                    EnforcedFromPodStart)
                {
                    NetworkPolicy = NetworkPolicy,
                };
    }

    private static DeploymentTargetIngressConfiguration?
        NormalizeIngress(DeploymentTargetIngressConfiguration? ingress) => ingress is null
        ? null
        : DeploymentTargetIngressConfiguration.Create(
            ingress.IngressClassName,
            ingress.ClusterIssuerName,
            ingress.PublicBaseDomain);
}

public sealed record DeploymentTargetIngressConfiguration(
    string IngressClassName,
    string ClusterIssuerName,
    string? PublicBaseDomain
)
{
    public const int MaximumNameLength = 253;

    public static DeploymentTargetIngressConfiguration Create(
        string ingressClassName,
        string clusterIssuerName,
        string? publicBaseDomain = null) => new(
        DeploymentTargetValueGuard.KubernetesResourceName(ingressClassName, nameof(ingressClassName)),
        DeploymentTargetValueGuard.KubernetesResourceName(clusterIssuerName, nameof(clusterIssuerName)),
        NormalizePublicBaseDomain(publicBaseDomain));

    public static bool IsValidPublicBaseDomain(string? value) =>
        !string.IsNullOrWhiteSpace(value) && DnsName.TryCreate(value, out _);

    private static string? NormalizePublicBaseDomain(string? publicBaseDomain)
    {
        if (publicBaseDomain is null)
            return null;

        try
        {
            return DnsName.Create(publicBaseDomain).Value;
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException(
                "Public base domain must be a valid ASCII DNS name.",
                nameof(publicBaseDomain),
                exception);
        }
    }

    public static bool IsValidKubernetesResourceName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var normalized = value.Trim();
        if (normalized.Length > MaximumNameLength)
            return false;

        var labels = normalized.Split('.');
        return labels.All(IsValidDnsLabel);
    }

    private static bool IsValidDnsLabel(string label)
    {
        if (label.Length is < 1 or > 63 || !IsLowerAlphaNumeric(label[0]) || !IsLowerAlphaNumeric(label[^1]))
            return false;

        return label.All(character => IsLowerAlphaNumeric(character) || character == '-');
    }

    private static bool IsLowerAlphaNumeric(char character) => character is >= 'a' and <= 'z' or >= '0' and <= '9';
}
