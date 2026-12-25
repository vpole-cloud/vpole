// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Audit.Contracts;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Application.Auditing;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Declarations;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Mediator;

namespace Pole.Features.ResourceConnections.Application.Commands;

/// <summary>
///     Starts the deletion of a connection; its network policies are removed afterwards. The version a user accepts is the
///     ID and the generation, which changes only with the desired policy. Git accepts the version in its approved plan. A
///     connection that is already being deleted stays as it is.
/// </summary>
[RequiresTenantPermission(ResourceConnectionsPermissions.Delete)]
public sealed record DeleteResourceConnection(
    string TenantId,
    string Name,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    ResourceConnectionPlanningVersion? Accepted = null
) : IMediatorRequest<ResourceConnectionCommandOutcome>, ITenantResourceCommand,
    ITenantResourceByNameOperation<ResourceConnection>
{
    string ITenantResourceCommand.ResourceKind => DeclarativeResourceConnectionProvider.ResourceKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Remove;
    string ITenantResourceByNameOperation.ResourceName => Name;
}

internal sealed class DeleteResourceConnectionHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    MongoBeginResourceConnectionDeletion deletion,
    ResourceConnectionAuditEntries auditEntries,
    IActorCommandTransaction transaction
) : IMediatorOutcomeHandler<DeleteResourceConnection, ResourceConnectionCommandOutcome>
{
    public Task<ResourceConnectionCommandOutcome> HandleAsync(
        DeleteResourceConnection command,
        CancellationToken cancellationToken)
    {
        // The name is not looked up again: another connection can have it by now.
        var connectionId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted?.ConnectionId ??
            throw new InvalidOperationException("An automation actor deletes only a connection that it accepted.");
        return transaction.RunAsync<ResourceConnectionCommandOutcome>(
            async (session, token) =>
            {
                if (await deletion.LoadAsync(command.TenantId, connectionId, session, token) is not { } current)
                    return Refused(new ResourceConnectionNameNotFound(command.Name));
                if (command.ExpectedVersions?.Contains(new ResourceVersion(current.Id, current.Generation)) == false)
                    return Refused(new ResourceConnectionVersionChanged(current.Id));
                if (command.Accepted is { } accepted && accepted != new ResourceConnectionPlanningVersion(
                        current.Id,
                        current.Revision,
                        current.ReferenceFence))
                    return Refused(new ResourceConnectionDeletionConflict(current.Id));

                return await deletion.BeginAsync(current, session, token) switch
                {
                    ResourceConnectionDeletion begun => await SavedAsync(begun, session, token),
                    ResourceConnectionDeletionConflict conflict => Refused(conflict),
                    ResourceConnectionGitOwned owned => Refused(owned),
                };
            },
            declined => new ResourceConnectionCommandError(declined),
            cancellationToken);
    }

    private async Task<ActorCommandStep<ResourceConnectionCommandOutcome>> SavedAsync(
        ResourceConnectionDeletion begun,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => new ActorCommandWritten<ResourceConnectionCommandOutcome>(
        new ResourceConnectionSaved(begun.Connection.Id, begun.Connection.Generation),
        begun.Started
            ? await auditEntries.MutationAsync(
                begun.Connection,
                ResourceConnectionAudit.DeletionRequested,
                session,
                cancellationToken)
            : new ActorMutation(begun.Connection.TenantId, []));

    private static ActorCommandStep<ResourceConnectionCommandOutcome> Refused(ResourceConnectionCommandError error) =>
        new ActorCommandRefused<ResourceConnectionCommandOutcome>(error);
}
