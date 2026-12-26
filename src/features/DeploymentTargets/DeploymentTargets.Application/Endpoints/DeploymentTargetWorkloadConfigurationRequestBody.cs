// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using FluentValidation;
using Pole.Features.DeploymentTargets.Domain;

namespace Pole.Features.DeploymentTargets.Application.Endpoints;

public sealed record DeploymentTargetWorkloadConfigurationRequestBody(
    DeploymentTargetIngressConfigurationRequestBody? Ingress,
    DeploymentTargetNetworkSourcesRequestBody NetworkSources,
    DeploymentTargetNetworkDestinationsRequestBody NetworkDestinations
);

public sealed record DeploymentTargetNetworkDestinationsRequestBody(
    Dictionary<string, DeploymentTargetNetworkDestinationRequestBody> Entries
);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(DeploymentTargetPodNetworkDestinationRequestBody), "Pod")]
[JsonDerivedType(typeof(DeploymentTargetCidrNetworkDestinationRequestBody), "Cidr")]
public closed record DeploymentTargetNetworkDestinationRequestBody;

public sealed record DeploymentTargetPodNetworkDestinationRequestBody(
    string Namespace,
    Dictionary<string, string> PodLabels,
    List<int> Ports
) : DeploymentTargetNetworkDestinationRequestBody;

public sealed record DeploymentTargetCidrNetworkDestinationRequestBody(
    List<string> Cidrs,
    List<int> Ports
) : DeploymentTargetNetworkDestinationRequestBody;

public sealed record DeploymentTargetNetworkSourcesRequestBody(
    Dictionary<string, DeploymentTargetNetworkSourceRequestBody> Entries
);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(DeploymentTargetPodNetworkSourceRequestBody), "Pod")]
[JsonDerivedType(typeof(DeploymentTargetCidrNetworkSourceRequestBody), "Cidr")]
public closed record DeploymentTargetNetworkSourceRequestBody;

public sealed record DeploymentTargetPodNetworkSourceRequestBody(
    string Namespace,
    Dictionary<string, string> PodLabels
) : DeploymentTargetNetworkSourceRequestBody;

public sealed record DeploymentTargetCidrNetworkSourceRequestBody(
    string Cidr
) : DeploymentTargetNetworkSourceRequestBody;

public sealed record DeploymentTargetIngressConfigurationRequestBody(
    string IngressClassName,
    string ClusterIssuerName,
    string? PublicBaseDomain = null
);

public sealed class DeploymentTargetWorkloadConfigurationRequestBodyValidator
    : AbstractValidator<DeploymentTargetWorkloadConfigurationRequestBody>
{
    public DeploymentTargetWorkloadConfigurationRequestBodyValidator()
    {
        RuleFor(body => body.NetworkSources)
            .NotNull()
            .SetValidator(new DeploymentTargetNetworkSourcesRequestBodyValidator());
        RuleFor(body => body.NetworkDestinations)
            .NotNull()
            .SetValidator(new DeploymentTargetNetworkDestinationsRequestBodyValidator());
        When(
            body => body.Ingress is not null,
            () => RuleFor(body => body.Ingress!)
                .SetValidator(new DeploymentTargetIngressConfigurationRequestBodyValidator()));
    }
}

public sealed class DeploymentTargetNetworkSourcesRequestBodyValidator
    : AbstractValidator<DeploymentTargetNetworkSourcesRequestBody>
{
    public DeploymentTargetNetworkSourcesRequestBodyValidator()
    {
        RuleFor(body => body.Entries)
            .Must(entries => entries is not null && entries.All(entry =>
                DeploymentTargetNetworkSources.IsValidName(entry.Key) && entry.Value switch
                {
                    DeploymentTargetPodNetworkSourceRequestBody pod =>
                        DeploymentTargetPodNetworkSource.IsValidNamespace(pod.Namespace) &&
                        DeploymentTargetPodNetworkSource.IsValid(pod.PodLabels),
                    DeploymentTargetCidrNetworkSourceRequestBody cidr => DeploymentTargetCidrNetworkSource.IsValid(
                        cidr.Cidr),
                    null => false,
                }))
            .WithMessage("Network sources require valid names and bounded pod or CIDR selectors.");
    }
}

public sealed class DeploymentTargetNetworkDestinationsRequestBodyValidator
    : AbstractValidator<DeploymentTargetNetworkDestinationsRequestBody>
{
    public DeploymentTargetNetworkDestinationsRequestBodyValidator()
    {
        RuleFor(body => body.Entries)
            .Must(entries => entries is not null && entries.All(entry =>
                DeploymentTargetNetworkSources.IsValidName(entry.Key) && entry.Value switch
                {
                    DeploymentTargetPodNetworkDestinationRequestBody pod => DeploymentTargetPodNetworkDestination
                        .IsValid(
                            pod.Namespace,
                            pod.PodLabels,
                            pod.Ports),
                    DeploymentTargetCidrNetworkDestinationRequestBody cidr =>
                        DeploymentTargetCidrNetworkDestination.IsValid(cidr.Cidrs, cidr.Ports),
                    null => false,
                }))
            .WithMessage("Network destinations require valid names, bounded pod or CIDR addresses, and ports.");
    }
}

public sealed class DeploymentTargetPodNetworkSourceRequestBodyValidator
    : AbstractValidator<DeploymentTargetPodNetworkSourceRequestBody>
{
    public DeploymentTargetPodNetworkSourceRequestBodyValidator()
    {
        RuleFor(body => body.Namespace)
            .Must(DeploymentTargetPodNetworkSource.IsValidNamespace)
            .WithMessage("Source namespace must be a Kubernetes DNS label.");
        RuleFor(body => body.PodLabels)
            .Must(DeploymentTargetPodNetworkSource.IsValid)
            .WithMessage("Source pod labels must be nonempty valid Kubernetes labels.");
    }
}

public sealed class DeploymentTargetCidrNetworkSourceRequestBodyValidator
    : AbstractValidator<DeploymentTargetCidrNetworkSourceRequestBody>
{
    public DeploymentTargetCidrNetworkSourceRequestBodyValidator()
    {
        RuleFor(body => body.Cidr)
            .Must(DeploymentTargetCidrNetworkSource.IsValid)
            .WithMessage("Source CIDR must be a bounded IP network.");
    }
}

public sealed class DeploymentTargetIngressConfigurationRequestBodyValidator
    : AbstractValidator<DeploymentTargetIngressConfigurationRequestBody>
{
    public DeploymentTargetIngressConfigurationRequestBodyValidator()
    {
        RuleFor(body => body.IngressClassName)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .MaximumLength(DeploymentTargetIngressConfiguration.MaximumNameLength)
            .Must(DeploymentTargetIngressConfiguration.IsValidKubernetesResourceName)
            .WithMessage("Ingress class name must be a valid Kubernetes resource name.");
        RuleFor(body => body.ClusterIssuerName)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .MaximumLength(DeploymentTargetIngressConfiguration.MaximumNameLength)
            .Must(DeploymentTargetIngressConfiguration.IsValidKubernetesResourceName)
            .WithMessage("Cluster issuer name must be a valid Kubernetes resource name.");
        RuleFor(body => body.PublicBaseDomain)
            .Must(value => value is null || DeploymentTargetIngressConfiguration.IsValidPublicBaseDomain(value))
            .WithMessage("Public base domain must be a valid ASCII DNS name.");
    }
}

internal static class DeploymentTargetWorkloadConfigurationRequestBodyExtensions
{
    public static DeploymentTargetWorkloadConfiguration ToDomain(
        this DeploymentTargetWorkloadConfigurationRequestBody body) => DeploymentTargetWorkloadConfiguration.Create(
        body.Ingress?.ToDomain(),
        body.NetworkSources.ToDomain(),
        body.NetworkDestinations.ToDomain());

    public static DeploymentTargetNetworkDestinations
        ToDomain(this DeploymentTargetNetworkDestinationsRequestBody body) => new(
        body.Entries.ToImmutableDictionary(
            entry => entry.Key,
            entry => entry.Value.ToDomain(),
            StringComparer.Ordinal));

    private static DeploymentTargetNetworkDestination ToDomain(
        this DeploymentTargetNetworkDestinationRequestBody body) => body switch
    {
        DeploymentTargetPodNetworkDestinationRequestBody pod => DeploymentTargetPodNetworkDestination.Create(
            pod.Namespace,
            pod.PodLabels,
            pod.Ports),
        DeploymentTargetCidrNetworkDestinationRequestBody cidr => DeploymentTargetCidrNetworkDestination.Create(
            cidr.Cidrs,
            cidr.Ports),
    };

    public static DeploymentTargetNetworkSources ToDomain(this DeploymentTargetNetworkSourcesRequestBody body) => new(
        body.Entries.ToImmutableDictionary(
            entry => entry.Key,
            entry => entry.Value.ToDomain(),
            StringComparer.Ordinal));

    public static DeploymentTargetNetworkSource ToDomain(this DeploymentTargetNetworkSourceRequestBody body) =>
        body switch
        {
            DeploymentTargetPodNetworkSourceRequestBody pod => DeploymentTargetPodNetworkSource.Create(
                pod.Namespace,
                pod.PodLabels),
            DeploymentTargetCidrNetworkSourceRequestBody cidr => DeploymentTargetCidrNetworkSource.Create(cidr.Cidr),
        };

    public static DeploymentTargetIngressConfiguration ToDomain(
        this DeploymentTargetIngressConfigurationRequestBody body) => DeploymentTargetIngressConfiguration.Create(
        body.IngressClassName,
        body.ClusterIssuerName,
        body.PublicBaseDomain);
}
