// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Database;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Auditing;
using Pole.Features.Telemetry.Application.Declarations;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;
using Pole.Features.Telemetry.Events;

namespace Pole.Features.Telemetry.Application.Destinations;

/// <summary>Who gives a destination access to the Secret keys that its settings name.</summary>
public enum TelemetrySecretGrants
{
    /// <summary>The write that creates or changes the destination.</summary>
    WithDestination,

    /// <summary><c>SecretBinding</c> declarations of the same GitOps source.</summary>
    DeclaredSeparately,
}

public sealed record ChangeTelemetryDestinationCommand(
    string TenantId,
    string Id,
    long ExpectedRevision,
    TelemetryDestinationSettings Settings,
    TelemetrySecretGrants SecretGrants
);

public sealed record DeleteTelemetryDestinationCommand(
    string TenantId,
    string Id,
    long ExpectedRevision
);

public sealed record TelemetryDestinationDeleted;

public sealed record TelemetryDestinationMissing;

public sealed record TelemetryDestinationRevisionConflict;

/// <summary>A binding or a group default sends telemetry to the destination.</summary>
public sealed record TelemetryDestinationInUse;

/// <summary>A GitOps source manages the destination, so it changes only through Git.</summary>
public sealed record TelemetryDestinationGitOwned;

public sealed record TelemetryDestinationNameAlreadyExists;

public sealed record TelemetryDestinationScopeUnavailable;

public sealed record TelemetryDestinationRegistrationConflict;

public sealed record TelemetryDestinationSecretAccessDenied;

public union CreateTelemetryDestinationWriteOutcome(
    TelemetryDestination,
    TelemetryDestinationNameAlreadyExists,
    TelemetryDestinationScopeUnavailable,
    TelemetryDestinationRegistrationConflict,
    TelemetryDestinationSecretAccessDenied,
    ActorDeclined);

public union ChangeTelemetryDestinationWriteOutcome(
    TelemetryDestination,
    TelemetryDestinationMissing,
    TelemetryDestinationRevisionConflict,
    TelemetryDestinationGitOwned,
    TelemetryDestinationSecretAccessDenied,
    ActorDeclined);

public union DeleteTelemetryDestinationWriteOutcome(
    TelemetryDestinationDeleted,
    TelemetryDestinationMissing,
    TelemetryDestinationRevisionConflict,
    TelemetryDestinationGitOwned,
    TelemetryDestinationInUse,
    TelemetryDestinationRegistrationConflict,
    ActorDeclined);

/// <summary>
///     Destination mutations. The document, its registration, Secret grants, event and audit record commit together.
/// </summary>
public sealed class TelemetryDestinationWrites(
    IMongoCollection<TelemetryDestination> destinations,
    CommandTransactions transactions,
    AdmitResourceScopeReference admitScope,
    IResourceRegistrar registrar,
    TelemetryDestinationSecretAccess secretAccess,
    TelemetryDestinationReferences references,
    TelemetryGitOwnership ownership,
    StoreOutboxWrites outbox,
    IActorTransaction actor,
    TimeProvider clock
)
{
    public Task<CreateTelemetryDestinationWriteOutcome> CreateAsync(
        TelemetryDestination destination,
        TelemetrySecretGrants secretGrants,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<CreateTelemetryDestinationWriteOutcome>(
        async (transaction, token) =>
        {
            var session = transaction.Session;
            if (await actor.EnterAsync(session, token) is ActorDeclined notEntered)
                return transaction.Abort(notEntered);

            if (await admitScope(
                    new AdmitResourceScopeReferenceRequest(
                        destination.TenantId,
                        destination.ResourceGroupId,
                        destination.IsolationScopeId,
                        null),
                    session,
                    token) is ResourceScopeReferenceUnavailable)
                return transaction.Abort(new TelemetryDestinationScopeUnavailable());
            if (await registrar.RegisterAsync(
                    new RegisterResourceRequest(
                        destination.TenantId,
                        destination.ResourceGroupId,
                        new ResourceRegistrationDescriptor(
                            TelemetryResourceTypes.Destination,
                            destination.Id,
                            destination.Name)),
                    session,
                    token) is not RegisteredResource)
                return transaction.Abort(new TelemetryDestinationRegistrationConflict());
            if (secretGrants == TelemetrySecretGrants.WithDestination &&
                await secretAccess.ApplyAsync(null, destination, session, token) is
                    TelemetryDestinationSecretAccessDenied denied)
                return transaction.Abort(denied);

            try
            {
                await destinations.InsertOneAsync(session, destination, cancellationToken: token);
            }
            catch (MongoWriteException error) when (MongoDuplicateKey.IsForIndex(
                                                        error,
                                                        TelemetryIndexes.DestinationName,
                                                        TelemetryCollections.Destinations))
            {
                return transaction.Abort(new TelemetryDestinationNameAlreadyExists());
            }

            await outbox(
                session,
                [TelemetryDestinationNotifications.Changed(destination, TelemetryDestinationChange.Created)],
                token);
            return await actor.CompleteAsync(TelemetryAudit.Created(destination), session, token) is
                ActorDeclined notCompleted
                ? transaction.Abort(notCompleted)
                : transaction.Commit(destination);
        },
        ct);

    public Task<ChangeTelemetryDestinationWriteOutcome> ChangeAsync(
        ChangeTelemetryDestinationCommand command,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<ChangeTelemetryDestinationWriteOutcome>(
        async (transaction, token) =>
        {
            var session = transaction.Session;
            if (await actor.EnterAsync(session, token) is ActorDeclined notEntered)
                return transaction.Abort(notEntered);

            var current = await destinations
                .Find(session, TelemetryDestinationFilters.ById(command.TenantId, command.Id))
                .FirstOrDefaultAsync(token);
            if (current is null)
                return transaction.Abort(new TelemetryDestinationMissing());
            if (!await AllowsChangeAsync(command.TenantId, command.Id, session, token))
                return transaction.Abort(new TelemetryDestinationGitOwned());
            if (current.Revision != command.ExpectedRevision)
                return transaction.Abort(new TelemetryDestinationRevisionConflict());

            var changed = current.ChangeSettings(command.Settings, clock.GetUtcNow().UtcDateTime);
            if (command.SecretGrants == TelemetrySecretGrants.WithDestination &&
                await secretAccess.ApplyAsync(current, changed, session, token) is
                    TelemetryDestinationSecretAccessDenied denied)
                return transaction.Abort(denied);

            var unchanged = ReferenceEquals(changed, current);
            if (unchanged)
            {
                // A grant may just have been restored; a concurrent change of these settings must release it.
                await references.FenceAsync(command.TenantId, command.Id, session, token);
            }
            else
            {
                var replaced = await destinations.ReplaceOneAsync(
                    session,
                    TelemetryDestinationFilters.AtRevision(command.TenantId, command.Id, current.Revision),
                    changed,
                    cancellationToken: token);
                if (replaced.MatchedCount != 1)
                    return transaction.Abort(new TelemetryDestinationRevisionConflict());

                await outbox(
                    session,
                    [TelemetryDestinationNotifications.Changed(changed, TelemetryDestinationChange.SettingsChanged)],
                    token);
            }

            var mutation = unchanged ? TelemetryAudit.Unchanged(current) : TelemetryAudit.Updated(current, changed);
            return await actor.CompleteAsync(mutation, session, token) is ActorDeclined notCompleted
                ? transaction.Abort(notCompleted)
                : transaction.Commit(changed);
        },
        ct);

    public Task<DeleteTelemetryDestinationWriteOutcome> DeleteAsync(
        DeleteTelemetryDestinationCommand command,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<DeleteTelemetryDestinationWriteOutcome>(
        async (transaction, token) =>
        {
            var session = transaction.Session;
            if (await actor.EnterAsync(session, token) is ActorDeclined notEntered)
                return transaction.Abort(notEntered);

            var current = await destinations
                .Find(session, TelemetryDestinationFilters.ById(command.TenantId, command.Id))
                .FirstOrDefaultAsync(token);
            if (current is null)
                return transaction.Abort(new TelemetryDestinationMissing());
            if (!await AllowsChangeAsync(command.TenantId, command.Id, session, token))
                return transaction.Abort(new TelemetryDestinationGitOwned());
            if (current.Revision != command.ExpectedRevision)
                return transaction.Abort(new TelemetryDestinationRevisionConflict());

            if (await references.AnyAsync(command.TenantId, command.Id, session, token))
                return transaction.Abort(new TelemetryDestinationInUse());

            // Unregistration also makes Secrets remove the destination's grants.
            if (await registrar.UnregisterAsync(
                    new UnregisterResourceRequest(
                        current.TenantId,
                        current.ResourceGroupId,
                        TelemetryResourceTypes.Destination,
                        current.Id),
                    session,
                    token) is not ResourceUnregistered)
                return transaction.Abort(new TelemetryDestinationRegistrationConflict());

            var deleted = await destinations.DeleteOneAsync(
                session,
                TelemetryDestinationFilters.AtRevision(command.TenantId, command.Id, current.Revision),
                cancellationToken: token);
            if (deleted.DeletedCount != 1)
                return transaction.Abort(new TelemetryDestinationRevisionConflict());

            await outbox(
                session,
                [TelemetryDestinationNotifications.Changed(current, TelemetryDestinationChange.Deleted)],
                token);
            return await actor.CompleteAsync(TelemetryAudit.Deleted(current), session, token) is
                ActorDeclined notCompleted
                ? transaction.Abort(notCompleted)
                : transaction.Commit(new TelemetryDestinationDeleted());
        },
        ct);

    private Task<bool> AllowsChangeAsync(
        string tenantId,
        string id,
        IClientSessionHandle session,
        CancellationToken ct) => ownership.AllowsChangeAsync(
        new AuthorizeGitResourceMutationRequest(tenantId, TelemetryDeclarationKinds.Destination, id),
        session,
        ct);
}
