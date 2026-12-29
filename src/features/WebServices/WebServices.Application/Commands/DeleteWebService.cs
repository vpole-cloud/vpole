// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Declarations;
using Pole.Features.WebServices.Application.Lifecycle;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;

namespace Pole.Features.WebServices.Application.Commands;

/// <summary>What an accepted plan removes: the service and the connections that the plan reviewed.</summary>
public sealed record AcceptedWebServiceRemoval(
    string WebServiceId,
    IReadOnlyList<ResourceConnectionPlanningVersion> Connections
);

/// <summary>A user's deletion. The connections that they saw are confirmed inside the transaction.</summary>
internal sealed record AuthorizedWebServiceRemoval(
    string WebServiceId
);

internal union WebServiceRemovalBasis(AcceptedWebServiceRemoval, AuthorizedWebServiceRemoval);

/// <summary>
///     Accepts the deletion of a service and starts the removal of its placement. Its documents and its name stay until
///     the placement is gone.
/// </summary>
/// <param name="ConfirmedConnections">
///     The confirmation of the connections that the deletion removes. Null confirms that there are none.
/// </param>
[RequiresTenantPermission(WebServicesPermissions.Delete)]
public sealed record DeleteWebService(
    string TenantId,
    string Name,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    string? ConfirmedConnections = null,
    AcceptedWebServiceRemoval? Accepted = null
) : IMediatorRequest<WebServiceCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<WebService>
{
    string ITenantResourceCommand.ResourceKind => WebServiceDeclarations.Kind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Remove;
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public sealed class DeleteWebServiceValidator : AbstractValidator<DeleteWebService>
{
    public DeleteWebServiceValidator() => RuleFor(command => command.ConfirmedConnections).MaximumLength(100);
}

internal sealed class DeleteWebServiceCommandHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadWebServiceByName loadService,
    ReloadWebService reloadService,
    LoadResourceDeployment loadSummary,
    LoadSinglePlacement loadPlacement,
    LoadResourceDeletionConfirmation loadConfirmation,
    ApplyWebServiceDeletion delete,
    WebServiceCommandTransaction transaction
) : IMediatorOutcomeHandler<DeleteWebService, WebServiceCommandOutcome>
{
    /// <summary>
    ///     A build that finishes at this moment does not refuse a user, so their deletion reads the service again. A Git
    ///     removal runs in the transaction of its run, which repeats as a whole.
    /// </summary>
    public Task<WebServiceCommandOutcome> HandleAsync(DeleteWebService command, CancellationToken cancellationToken)
    {
        if (authorizedNames.IdOf(command, actors.Current) is not { } authorizedId)
            return AttemptAsync(
                command,
                command.Accepted ?? throw new InvalidOperationException(
                    "An automation actor deletes only a service that it accepted."),
                cancellationToken);

        return ResourceDeploymentRevisionRetry.RunAsync(
            ct => AttemptAsync(command, new AuthorizedWebServiceRemoval(authorizedId), ct),
            outcome => outcome.LostRace(),
            cancellationToken);
    }

    private async Task<WebServiceCommandOutcome> AttemptAsync(
        DeleteWebService command,
        WebServiceRemovalBasis basis,
        CancellationToken cancellationToken)
    {
        var (expectedId, reviewedConnections) = basis switch
        {
            AcceptedWebServiceRemoval accepted => (accepted.WebServiceId, accepted.Connections),
            AuthorizedWebServiceRemoval authorized => (authorized.WebServiceId,
                (IReadOnlyList<ResourceConnectionPlanningVersion>?)null),
        };
        var service = await loadService(command.TenantId, command.Name, cancellationToken);
        if (service is null || service.Id != expectedId)
            return new WebServiceCommandError(new WebServiceNameNotFound(command.Name));
        if (command.ExpectedVersions?.Contains(new ResourceVersion(service.Id, service.ConfigurationRevision)) == false)
            return new WebServiceCommandError(new WebServiceVersionChanged(service.Id));
        if (service.Lifecycle is DeletingWebServiceLifecycle)
        {
            var deleting = new PlacedWebService(
                service,
                await loadSummary(
                    new LoadResourceDeploymentRequest(
                        service.TenantId,
                        WebServiceResourceDeployment.ResourceType,
                        service.Id),
                    cancellationToken: cancellationToken));
            return await transaction.RunUnchangedAsync(
                service.TenantId,
                (_, _) => Task.FromResult<WebServiceStepOutcome>(deleting),
                cancellationToken);
        }

        if (await loadPlacement(
                new ResourceDeploymentPlanningRequest(
                    service.TenantId,
                    WebServiceResourceDeployment.ResourceType,
                    service.Id),
                cancellationToken) is not { } placement)
            return new WebServiceCommandError(new WebServiceHasNoActiveDeployments(service.Id));

        return await transaction.RunAsync(
            new WebServiceUsageChange(
                service.TenantId,
                service.Id,
                new DeleteQuotaMutation<WebServiceQuotaInput>(
                    WebServiceDeploymentWorkflow.ToQuotaInput(
                        placement.Compute,
                        placement.FixedReplicas,
                        service.Spec))),
            async (session, token) =>
            {
                if (await reloadService(service, session, token) is not { } current)
                    return new WebServiceCommandError(new WebServiceChangedMeanwhile(service.Id));

                if (reviewedConnections is null && command.ConfirmedConnections != await loadConfirmation(
                        new ResourceDeletionConnectionsRequest(
                            current.TenantId,
                            WebServiceResourceDeployment.ResourceType,
                            current.Id),
                        session,
                        token))
                    return new WebServiceCommandError(new WebServiceConnectionsNotConfirmed(current.Id));

                return await delete(
                        new ApplyWebServiceDeletionRequest(
                            current,
                            new ResourceDeploymentSetDeletionRequest(
                                current.TenantId,
                                WebServiceResourceDeployment.ResourceType,
                                current.Id,
                                current.ActiveRevision,
                                [
                                    new ResourceDeploymentSetDeletionItem(
                                        placement.DeploymentId,
                                        placement.Revision,
                                        new ComputeProfileReference(placement.Compute.ComputeProfileId)),
                                ]),
                            // A repository removes a hostname only when it declared that hostname.
                            RemovesCustomHostnames: basis is AuthorizedWebServiceRemoval,
                            reviewedConnections),
                        session,
                        token) switch
                    {
                        WebServiceDeletionApplied applied => new PlacedWebService(
                            current,
                            applied.Deployments.Single(),
                            WebServiceAudit.Entry(current, WebServiceAudit.DeletionRequested)),
                        WebServiceUpdateConflict conflict => new WebServiceCommandError(conflict),
                        WebServiceHostnameAttachmentRemovalRequired hostname => new WebServiceCommandError(hostname),
                        SourceBuildWebServiceHasActiveJobs builds => new WebServiceCommandError(builds),
                        ResourceDeploymentMutationError rejected => new WebServiceCommandError(rejected),
                    };
            },
            cancellationToken);
    }
}
