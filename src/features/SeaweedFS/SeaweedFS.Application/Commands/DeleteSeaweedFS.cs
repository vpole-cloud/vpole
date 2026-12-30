// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Lifecycle;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Mediator;
using Pole.Retention;

namespace Pole.Features.SeaweedFS.Application.Commands;

/// <summary>The instance and the connections that an approved removal plan names.</summary>
public sealed record AcceptedSeaweedFSRemoval(
    string SeaweedFSId,
    IReadOnlyList<ResourceConnectionPlanningVersion> Connections
);

/// <summary>
///     Closes an instance and removes its connections. Its data and quota stay until the deadline, and a user can restore
///     it before then, without the connections. A repeated deletion changes nothing and keeps the deadline.
/// </summary>
[RequiresTenantPermission(SeaweedFSPermissions.Delete)]
public sealed record DeleteSeaweedFS(
    string TenantId,
    string Name,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    string? ConfirmedConnections = null,
    AcceptedSeaweedFSRemoval? Accepted = null
) : IMediatorRequest<SeaweedFSCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<SeaweedFSService>
{
    string ITenantResourceCommand.ResourceKind => SeaweedFSResourceDeployment.GitOpsKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Remove;
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public sealed class DeleteSeaweedFSValidator : AbstractValidator<DeleteSeaweedFS>
{
    public DeleteSeaweedFSValidator() => RuleFor(command => command.ConfirmedConnections).MaximumLength(100);
}

internal sealed class DeleteSeaweedFSHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadSeaweedFSByName loadInstance,
    ReloadSeaweedFS reloadInstance,
    LoadResourceDeployment loadPlacement,
    LoadSinglePlacement loadSinglePlacement,
    LoadResourceDeletionConfirmation loadConfirmation,
    BeginSeaweedFSDeletion beginDeletion,
    SeaweedFSProvisioning provisioning,
    SeaweedFSCommandTransaction transaction,
    IOptions<DeletedResourceSettings> settings,
    TimeProvider clock
) : IMediatorOutcomeHandler<DeleteSeaweedFS, SeaweedFSCommandOutcome>
{
    /// <summary>The reconciler moves a placement too, so only that conflict is repeated, with every check.</summary>
    public Task<SeaweedFSCommandOutcome> HandleAsync(DeleteSeaweedFS command, CancellationToken cancellationToken) =>
        ResourceDeploymentRevisionRetry.RunAsync(
            ct => AttemptAsync(command, ct),
            outcome => outcome.Value is SeaweedFSCommandError
            {
                Value: ResourceDeploymentMutationError { Value: ResourceDeploymentChanged },
            },
            cancellationToken);

    private async Task<SeaweedFSCommandOutcome> AttemptAsync(
        DeleteSeaweedFS command,
        CancellationToken cancellationToken)
    {
        var expectedId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted?.SeaweedFSId ??
            throw new InvalidOperationException("An automation actor deletes only an instance that it accepted.");
        var instance = await loadInstance(command.TenantId, command.Name, cancellationToken);
        if (instance is null || instance.Id != expectedId)
            return new SeaweedFSCommandError(new SeaweedFSNameNotFound(command.Name));
        if (command.ExpectedVersions?.Contains(new ResourceVersion(instance.Id, instance.Revision)) == false)
            return new SeaweedFSCommandError(new SeaweedFSRevisionChanged(instance.Id));

        if (instance.Lifecycle is not (PreparedSeaweedFSLifecycle or ActiveSeaweedFSLifecycle))
            return await transaction.RunAsync(
                instance,
                async (_, token) => await loadPlacement(PlacementOf(instance), cancellationToken: token) is { } deleting
                    ? new PlacedSeaweedFS(instance, deleting, Changed: false)
                    : PlacementUnavailable(instance),
                cancellationToken);

        if (await loadSinglePlacement(
                new ResourceDeploymentPlanningRequest(
                    instance.TenantId,
                    SeaweedFSResourceDeployment.ResourceType,
                    instance.Id),
                cancellationToken) is not { } placement)
            return PlacementUnavailable(instance);

        return await transaction.RunAsync(
            instance,
            async (session, token) =>
            {
                if (await reloadInstance(instance, session, token) is not { } current)
                    return command.ExpectedVersions is null
                        ? new SeaweedFSCommandError(new SeaweedFSUpdateConflict(instance.Id))
                        : new SeaweedFSCommandError(new SeaweedFSRevisionChanged(instance.Id));

                if (command.Accepted is null && command.ConfirmedConnections != await loadConfirmation(
                        new ResourceDeletionConnectionsRequest(
                            current.TenantId,
                            SeaweedFSResourceDeployment.ResourceType,
                            current.Id),
                        session,
                        token))
                    return new SeaweedFSCommandError(new SeaweedFSConnectionsNotConfirmed(current.Id));

                var deletion = new SeaweedFSDeletion(
                    current,
                    current.BeginDeletion(clock.GetUtcNow().UtcDateTime, settings.Value.Retention),
                    command.Accepted?.Connections);
                return await beginDeletion(deletion, session, token) switch
                {
                    SeaweedFSDeletionStarted => await CloseAsync(
                        deletion,
                        SeaweedFSApplyTarget.Of(placement),
                        session,
                        token),
                    SeaweedFSUpdateConflict conflict => new SeaweedFSCommandError(conflict),
                    SeaweedFSGitOwnedConfiguration owned => new SeaweedFSCommandError(owned),
                };
            },
            cancellationToken);
    }

    /// <summary>A prepared instance never ran, and applying its placement would start it.</summary>
    private async Task<SeaweedFSStepOutcome> CloseAsync(
        SeaweedFSDeletion deletion,
        SeaweedFSApplyTarget target,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var deleted = deletion.Replacement;
        if (!deletion.Current.IsActive)
            return await loadPlacement(PlacementOf(deleted), cancellationToken: cancellationToken) is { } prepared
                ? Placed(prepared)
                : PlacementUnavailable(deleted);

        return await provisioning.ApplyPlacementAsync(deleted, target, session, cancellationToken) switch
        {
            PlacementSummaryDto applied => Placed(applied),
            SeaweedFSCommandError error => error,
        };

        PlacedSeaweedFS Placed(PlacementSummaryDto placement) => new(
            deleted,
            placement,
            SeaweedFSAudit.Entry(deleted, SeaweedFSAudit.DeletionRequested, []));
    }

    private static LoadResourceDeploymentRequest PlacementOf(SeaweedFSService instance) => new(
        instance.TenantId,
        SeaweedFSResourceDeployment.ResourceType,
        instance.Id);

    private static SeaweedFSCommandError PlacementUnavailable(SeaweedFSService instance) => new(
        new ResourceDeploymentMutationError(new ResourceDeploymentPlacementUnavailable(instance.Id)));
}
