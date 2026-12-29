// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using FluentValidation;
using MongoDB.Bson;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Declarations;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;

namespace Pole.Features.WebServices.Application.Commands;

/// <summary>Where the image comes from. It is named, so that a forgotten image does not make a service that waits.</summary>
public enum WebServiceCreationMode { Image, SourceBuild }

/// <summary>Without a scope the service gets the default scope of its group, without a profile the default profile.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WebServicePlacementSpec(
    string? IsolationScope = null,
    string? ComputeProfile = null
);

/// <summary>
///     Creates a service in one step. With an image it runs and has its first release. With a source build it waits for
///     the configuration of that build.
/// </summary>
[RequiresTenantPermission(WebServicesPermissions.Write)]
public sealed record CreateWebService(
    string TenantId,
    string Name,
    string ResourceGroup,
    WebServiceCreationMode CreationMode,
    WebServiceCommandSpec Spec,
    ImmutableHashSet<string> Tags,
    WebServiceExposureMode Exposure,
    int Replicas,
    WebServicePlacementSpec? Placement = null
) : IMediatorRequest<WebServiceCommandOutcome>, ITenantResourceCommand, ITenantResourceGroupByNameTarget
{
    string ITenantResourceCommand.ResourceKind => WebServiceDeclarations.Kind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceGroupByNameTarget.ResourceGroupName => ResourceGroup;
}

public sealed class CreateWebServiceValidator : AbstractValidator<CreateWebService>
{
    public CreateWebServiceValidator()
    {
        RuleFor(command => command.Name)
            .Must(WebServiceName.IsValid)
            .WithMessage(
                "Name must start with a lowercase letter, end with a letter or digit, and contain only lowercase " +
                $"letters, digits and hyphens (maximum {WebServiceName.MaximumLength} characters).");
        RuleFor(command => command.ResourceGroup).NotEmpty();
        RuleFor(command => command.CreationMode).IsInEnum();
        RuleFor(command => command.Spec).NotNull().SetValidator(new WebServiceCommandSpecValidator());
        RuleFor(command => command)
            .Must(command => command.CreationMode == WebServiceCreationMode.SourceBuild == command.Spec.Image is null)
            .When(command => command.Spec is not null)
            .WithMessage("Provide an image for image mode; source build mode must omit the image.");
        // A binding needs the service first, so a new service cannot use a Secret or a connection yet.
        RuleFor(command => command.Spec.Config)
            .Must(config => config.SecretEnvironmentReferences is null or { Count: 0 } &&
                config.ConnectionEnvironmentReferences is null or { Count: 0 })
            .When(command => command.Spec?.Config is not null)
            .WithMessage("Create the web service before authorizing dependency references.");
        RuleFor(command => command.Tags).NotNull();
        RuleFor(command => command.Replicas).InclusiveBetween(1, WebServiceAutoscalingRules.MaximumReplicas);
        RuleFor(command => command.Exposure).IsInEnum();
        RuleFor(command => command)
            .Must(command => command.Spec?.Config?.PortMappings?.FirstOrDefault() is { } port &&
                WebServicePublicIngressPort.TryResolve(port.Protocol, port.TargetPort, out _))
            .When(command => command.Exposure is WebServiceExposureMode.Public)
            .WithMessage("Public web services require a TCP mapping with a numeric target port.");
    }
}

internal sealed class CreateWebServiceHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    WebServiceReferenceResolver references,
    WebServicePublicAccess publicAccess,
    WebServiceProvisioning provisioning,
    WebServiceCommandTransaction transaction
) : IMediatorOutcomeHandler<CreateWebService, WebServiceCommandOutcome>
{
    public async Task<WebServiceCommandOutcome> HandleAsync(
        CreateWebService command,
        CancellationToken cancellationToken)
    {
        var groupId = authorizedNames.IdOf(command, actors.Current) ?? throw new InvalidOperationException(
            $"An automation actor creates a service through {nameof(PrepareWebService)}, with the IDs it accepted.");
        var resolved = await references.ResolveAsync(
            command.TenantId,
            groupId,
            command.Placement ?? new WebServicePlacementSpec(),
            cancellationToken);
        if (resolved is WebServiceCommandError unavailable)
            return unavailable;
        var selected = (SelectedWebServiceReferences)resolved.Value;

        DeploymentTargetPublicIngressDto? publicTarget = null;
        if (command.Exposure is WebServiceExposureMode.Public)
        {
            var admitted = await publicAccess.AdmitAsync(
                command.TenantId,
                selected.IsolationScopeId,
                selected.Target.Id,
                cancellationToken);
            if (admitted is not DeploymentTargetPublicIngressDto target)
                return new WebServiceCommandError(WebServiceDeploymentWorkflow.ToAdmissionError(admitted));
            publicTarget = target;
        }

        var service = WebServiceFactory.Create(
            command.Name,
            command.TenantId,
            selected.ResourceGroupId,
            selected.IsolationScopeId,
            command.Spec.ToDomain(
                command.Spec.Image is { } image
                    ? new ImageInfo(image.Server, image.Name, image.Tag, SecretName: null)
                    : new UnboundSourceBuildImage(),
                ImmutableDictionary<string, SecretEnvironmentReference>.Empty,
                ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty),
            WebServiceExposure.Create(command.Exposure),
            WebServiceFactory.DefaultOptions with
            {
                Id = ObjectId.GenerateNewId().ToString(),
                Tags = command.Tags,
                Lifecycle = command.CreationMode is WebServiceCreationMode.SourceBuild
                    ? new PreparedWebServiceLifecycle()
                    : new ActiveWebServiceLifecycle(),
            });
        return await transaction.RunAsync(
            new WebServiceUsageChange(
                service.TenantId,
                service.Id,
                new CreateQuotaMutation<WebServiceQuotaInput>(
                    WebServiceDeploymentWorkflow.ToQuotaInput(
                        selected.Compute.ToResourceDeploymentConfiguration(),
                        command.Replicas,
                        service.Spec))),
            (session, token) => provisioning.CreateAsync(
                new NewWebService(service, selected, command.Replicas, publicTarget),
                session,
                token),
            cancellationToken);
    }
}
