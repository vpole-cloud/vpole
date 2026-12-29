// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Quotas.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Declarations;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;

namespace Pole.Features.WebServices.Application.Commands;

/// <param name="BuildConfigurationId">The build that will deliver the image, when the spec names no image.</param>
public sealed record AcceptedWebServiceReferences(
    string WebServiceId,
    string ResourceGroupId,
    string IsolationScopeId,
    string DeploymentTargetId,
    string ComputeProfileId,
    string? BuildConfigurationId
);

/// <summary>
///     Creates a service that does not run yet, so that a declaration can bind Secrets and connections to it before
///     <see cref="ConfigureWebService" /> starts it. The Secrets and connections of the spec wait for that command too.
/// </summary>
[RequiresTenantPermission(WebServicesPermissions.Write)]
public sealed record PrepareWebService(
    string TenantId,
    string Name,
    string ResourceGroup,
    WebServiceCommandSpec Spec,
    ImmutableHashSet<string> Tags,
    int Replicas,
    string ComputeProfile,
    AcceptedWebServiceReferences Accepted
) : IMediatorRequest<WebServiceCommandOutcome>, ITenantResourceCommand, ITenantResourceGroupByNameTarget
{
    string ITenantResourceCommand.ResourceKind => WebServiceDeclarations.Kind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceGroupByNameTarget.ResourceGroupName => ResourceGroup;
}

public sealed class PrepareWebServiceValidator : AbstractValidator<PrepareWebService>
{
    public PrepareWebServiceValidator()
    {
        RuleFor(command => command.Name).Must(WebServiceName.IsValid);
        RuleFor(command => command.Spec).NotNull().SetValidator(new WebServiceCommandSpecValidator());
        RuleFor(command => command.Tags).NotNull();
        RuleFor(command => command.Replicas).InclusiveBetween(1, WebServiceAutoscalingRules.MaximumReplicas);
        RuleFor(command => command.Accepted).NotNull();
        RuleFor(command => command)
            .Must(command => command.Spec?.Image is null == command.Accepted?.BuildConfigurationId is not null)
            .WithMessage("Name either an image or the build that delivers it.");
    }
}

internal sealed class PrepareWebServiceHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    WebServiceReferenceResolver references,
    WebServiceProvisioning provisioning,
    WebServiceCommandTransaction transaction
) : IMediatorOutcomeHandler<PrepareWebService, WebServiceCommandOutcome>
{
    public async Task<WebServiceCommandOutcome> HandleAsync(
        PrepareWebService command,
        CancellationToken cancellationToken)
    {
        // A user gets the group that their role was just checked for, whatever ID the command carries.
        var groupId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted.ResourceGroupId;
        var resolved = await references.ResolveAcceptedAsync(
            command.TenantId,
            command.Accepted with { ResourceGroupId = groupId },
            cancellationToken);
        if (resolved is WebServiceCommandError unavailable)
            return unavailable;
        var selected = (SelectedWebServiceReferences)resolved.Value;

        var spec = command.Spec.ToDomain(
            command.Spec.Image is { } image
                ? new ImageInfo(image.Server, image.Name, image.Tag, SecretName: null)
                : WebServiceImageFactory.Pending(command.Accepted.BuildConfigurationId!),
            ImmutableDictionary<string, SecretEnvironmentReference>.Empty,
            ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty);
        return await transaction.RunAsync(
            new WebServiceUsageChange(
                command.TenantId,
                command.Accepted.WebServiceId,
                new CreateQuotaMutation<WebServiceQuotaInput>(
                    WebServiceDeploymentWorkflow.ToQuotaInput(
                        selected.Compute.ToResourceDeploymentConfiguration(),
                        command.Replicas,
                        spec))),
            (session, token) => provisioning.PrepareAsync(
                new WebServicePreparation(
                    command.TenantId,
                    command.Accepted.WebServiceId,
                    command.Name,
                    spec,
                    command.Tags,
                    command.Replicas,
                    command.ComputeProfile,
                    selected),
                session,
                token),
            cancellationToken);
    }
}
