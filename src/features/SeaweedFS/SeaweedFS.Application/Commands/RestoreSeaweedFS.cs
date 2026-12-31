// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Mediator;

namespace Pole.Features.SeaweedFS.Application.Commands;

/// <summary>
///     Brings a deleted instance back before its purge. A repository cannot ask for it, so only a user sends the command.
///     With expected versions, the instance is restored only while it has one of them.
/// </summary>
[RequiresTenantPermission(SeaweedFSPermissions.Write)]
public sealed record RestoreSeaweedFS(
    string TenantId,
    string Name,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null
) : IMediatorRequest<SeaweedFSCommandOutcome>, ITenantResourceByNameOperation<SeaweedFSService>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

internal sealed class RestoreSeaweedFSHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadSeaweedFSByName loadInstance,
    ReloadSeaweedFS reloadInstance,
    LoadSinglePlacement loadSinglePlacement,
    SeaweedFSProvisioning provisioning,
    RestoreConnectionsForResource restoreConnections,
    SeaweedFSCommandTransaction transaction,
    TimeProvider clock
) : IMediatorOutcomeHandler<RestoreSeaweedFS, SeaweedFSCommandOutcome>
{
    /// <summary>The reconciler moves a placement too, so only that conflict is repeated, with every check.</summary>
    public Task<SeaweedFSCommandOutcome> HandleAsync(RestoreSeaweedFS command, CancellationToken cancellationToken) =>
        ResourceDeploymentRevisionRetry.RunAsync(
            ct => AttemptAsync(command, ct),
            outcome => outcome.Value is SeaweedFSCommandError
            {
                Value: ResourceDeploymentMutationError { Value: ResourceDeploymentChanged },
            },
            cancellationToken);

    private async Task<SeaweedFSCommandOutcome> AttemptAsync(
        RestoreSeaweedFS command,
        CancellationToken cancellationToken)
    {
        var expectedId = authorizedNames.IdOf(command, actors.Current);
        var instance = await loadInstance(command.TenantId, command.Name, cancellationToken);
        if (instance is null || instance.Id != expectedId)
            return new SeaweedFSCommandError(new SeaweedFSNameNotFound(command.Name));
        if (command.ExpectedVersions?.Contains(new ResourceVersion(instance.Id, instance.Revision)) == false)
            return new SeaweedFSCommandError(new SeaweedFSRevisionChanged(instance.Id));
        if (!instance.Lifecycle.IsRestorable(clock.GetUtcNow().UtcDateTime))
            return new SeaweedFSCommandError(new SeaweedFSRestoreUnavailable(instance.Id));

        if (await loadSinglePlacement(
                new ResourceDeploymentPlanningRequest(
                    instance.TenantId,
                    SeaweedFSResourceDeployment.ResourceType,
                    instance.Id),
                cancellationToken) is not { } placement)
            return new SeaweedFSCommandError(
                new ResourceDeploymentMutationError(new ResourceDeploymentPlacementUnavailable(instance.Id)));

        return await transaction.RunAsync(
            instance,
            async (session, token) =>
            {
                if (await reloadInstance(instance, session, token) is not { } current)
                    return command.ExpectedVersions is null
                        ? new SeaweedFSCommandError(new SeaweedFSUpdateConflict(instance.Id))
                        : new SeaweedFSCommandError(new SeaweedFSRevisionChanged(instance.Id));

                // The deadline can pass while the transaction waits or is repeated.
                var now = clock.GetUtcNow().UtcDateTime;
                if (!current.Lifecycle.IsRestorable(now))
                    return new SeaweedFSCommandError(new SeaweedFSRestoreUnavailable(current.Id));

                return await provisioning.RestoreAsync(
                        current,
                        SeaweedFSApplyTarget.Of(placement),
                        now,
                        session,
                        token) switch
                    {
                        PlacedSeaweedFS restored => await RestoreConnectionsAsync(restored, session, token),
                        SeaweedFSCommandError error => error,
                    };
            },
            cancellationToken);
    }

    /// <summary>The instance is stored as active before this, so its connections find its endpoint.</summary>
    private async Task<SeaweedFSStepOutcome> RestoreConnectionsAsync(
        PlacedSeaweedFS restored,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var instance = restored.Instance;
        return await restoreConnections(
                new RestoreConnectionsForResourceRequest(
                    instance.TenantId,
                    SeaweedFSResourceDeployment.ResourceType,
                    instance.Id),
                session,
                cancellationToken) switch
            {
                LostResourceConnections lost => restored with
                {
                    AuditEntry = SeaweedFSAudit.Entry(instance, SeaweedFSAudit.Restored, []),
                    LostConnections = lost,
                },
                ResourceConnectionCascadeConflict => new SeaweedFSCommandError(
                    new SeaweedFSUpdateConflict(instance.Id)),
            };
    }
}
