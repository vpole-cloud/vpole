// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Auditing;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Bindings;

/// <summary>
///     <see cref="ExpectedVersions" /> also accepts <see cref="TelemetryChoiceVersions.NothingChosen" />; null sets no
///     condition.
/// </summary>
public sealed record SetTelemetryGroupDefaultCommand(
    string TenantId,
    string ResourceGroupId,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions,
    DestinationDelivery Delivery
);

public sealed record RemoveTelemetryGroupDefaultCommand(
    string TenantId,
    string ResourceGroupId,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions
);

public sealed record TelemetryGroupDefaultRemoved;

public sealed record TelemetryGroupDefaultMissing;

public sealed record TelemetryGroupDefaultRevisionChanged;

/// <summary>The group is being deleted or no longer exists.</summary>
public sealed record TelemetryGroupUnavailable;

public union SetTelemetryGroupDefaultWriteOutcome(
    TelemetryGroupDefault,
    TelemetryGroupUnavailable,
    TelemetryGroupDefaultRevisionChanged,
    TelemetryDestinationMissing,
    ActorDeclined);

public union RemoveTelemetryGroupDefaultWriteOutcome(
    TelemetryGroupDefaultRemoved,
    TelemetryGroupDefaultMissing,
    TelemetryGroupDefaultRevisionChanged,
    ActorDeclined);

/// <summary>Changes of a group's default. The default, its event and its audit record commit together.</summary>
public sealed class TelemetryGroupDefaultWrites(
    IMongoCollection<TelemetryGroupDefault> groupDefaults,
    MongoRunTransaction transactions,
    AdmitResourceGroups admitGroups,
    GetResourceGroupOwnership getGroup,
    TelemetryDestinationReferences references,
    StoreOutboxWrites outbox,
    IActorTransaction actor,
    TimeProvider clock
)
{
    public async Task<SetTelemetryGroupDefaultWriteOutcome> SetAsync(
        SetTelemetryGroupDefaultCommand command,
        CancellationToken ct)
    {
        var groupName = await GroupNameAsync(command.TenantId, command.ResourceGroupId, ct);
        return await transactions.InvokeOutcomeAsync<SetTelemetryGroupDefaultWriteOutcome>(
            async (transaction, token) =>
            {
                var session = transaction.Session;
                if (await actor.EnterAsync(session, token) is ActorDeclined notEntered)
                    return transaction.Abort(notEntered);

                // Admission fences the group, which also puts concurrent changes of its default in order.
                if (await admitGroups(
                        new AdmitResourceGroupsRequest(command.TenantId, [command.ResourceGroupId]),
                        session,
                        token) is ResourceGroupsUnavailable)
                    return transaction.Abort(new TelemetryGroupUnavailable());

                var current = await LoadAsync(command.TenantId, command.ResourceGroupId, session, token);
                if (command.ExpectedVersions?.Contains(TelemetryChoiceVersions.Of(current, command.ResourceGroupId)) ==
                    false)
                    return transaction.Abort(new TelemetryGroupDefaultRevisionChanged());
                if (await references.FenceAsync(command.TenantId, command.Delivery.DestinationId, session, token) is not
                    { } destination)
                    return transaction.Abort(new TelemetryDestinationMissing());

                var now = clock.GetUtcNow().UtcDateTime;
                var changed = current?.ChangeDelivery(command.Delivery, now) ??
                    TelemetryBindingFactory.CreateGroupDefault(
                        command.TenantId,
                        command.ResourceGroupId,
                        command.Delivery,
                        new TelemetryBindingFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), now));
                var unchanged = ReferenceEquals(changed, current);
                if (!unchanged)
                {
                    if (current is null)
                        await groupDefaults.InsertOneAsync(session, changed, cancellationToken: token);
                    else if ((await groupDefaults.ReplaceOneAsync(
                                 session,
                                 TelemetryGroupDefaultFilters.AtRevision(current),
                                 changed,
                                 cancellationToken: token)).MatchedCount != 1)
                        return transaction.Abort(new TelemetryGroupDefaultRevisionChanged());
                    await outbox(session, [EffectiveTelemetryNotifications.Changed(changed)], token);
                }

                var mutation = unchanged
                    ? new ActorMutation(command.TenantId, [])
                    : TelemetryBindingAudit.DefaultSet(groupName, current, changed, destination);
                return await actor.CompleteAsync(mutation, session, token) is ActorDeclined notCompleted
                    ? transaction.Abort(notCompleted)
                    : transaction.Commit(changed);
            },
            ct);
    }

    public async Task<RemoveTelemetryGroupDefaultWriteOutcome> RemoveAsync(
        RemoveTelemetryGroupDefaultCommand command,
        CancellationToken ct)
    {
        var groupName = await GroupNameAsync(command.TenantId, command.ResourceGroupId, ct);
        return await transactions.InvokeOutcomeAsync<RemoveTelemetryGroupDefaultWriteOutcome>(
            async (transaction, token) =>
            {
                var session = transaction.Session;
                if (await actor.EnterAsync(session, token) is ActorDeclined notEntered)
                    return transaction.Abort(notEntered);

                if (await LoadAsync(command.TenantId, command.ResourceGroupId, session, token) is not { } current)
                    return transaction.Abort(new TelemetryGroupDefaultMissing());
                if (command.ExpectedVersions?.Contains(TelemetryChoiceVersions.Of(current, command.ResourceGroupId)) ==
                    false || (await groupDefaults.DeleteOneAsync(
                        session,
                        TelemetryGroupDefaultFilters.AtRevision(current),
                        cancellationToken: token)).DeletedCount != 1)
                    return transaction.Abort(new TelemetryGroupDefaultRevisionChanged());

                await outbox(session, [EffectiveTelemetryNotifications.Changed(current)], token);
                return await actor.CompleteAsync(
                    TelemetryBindingAudit.DefaultRemoved(groupName, current),
                    session,
                    token) is ActorDeclined notCompleted
                    ? transaction.Abort(notCompleted)
                    : transaction.Commit(new TelemetryGroupDefaultRemoved());
            },
            ct);
    }

    private async Task<string> GroupNameAsync(
        string tenantId,
        string resourceGroupId,
        CancellationToken ct) => await getGroup(tenantId, resourceGroupId, ct) switch
    {
        ResourceGroupOwnership group => group.Name,
        ResourceGroupOwnershipError error => error switch
        {
            ResourceGroupOwnershipDeleting deleting => deleting.Name,
            ResourceGroupOwnershipNotFound => resourceGroupId,
        },
    };

    private async Task<TelemetryGroupDefault?> LoadAsync(
        string tenantId,
        string resourceGroupId,
        IClientSessionHandle session,
        CancellationToken ct) => await groupDefaults
        .Find(session, TelemetryGroupDefaultFilters.ForGroup(tenantId, resourceGroupId))
        .FirstOrDefaultAsync(ct);
}
