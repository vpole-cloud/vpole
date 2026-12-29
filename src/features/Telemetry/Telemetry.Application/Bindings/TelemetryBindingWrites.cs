// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Auditing;
using Pole.Features.Telemetry.Application.Declarations;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;
using Pole.Workloads;

namespace Pole.Features.Telemetry.Application.Bindings;

/// <summary>The ID and manifest name that a GitOps source gave its binding.</summary>
public sealed record TelemetryBindingDeclarationIdentity(
    string Id,
    string Name
);

/// <summary>
///     <see cref="ExpectedVersions" /> also accepts <see cref="TelemetryChoiceVersions.NothingChosen" />; null sets no
///     condition. <see cref="Declared" /> names a new binding of a GitOps source.
/// </summary>
public sealed record SetTelemetryBindingCommand(
    string TenantId,
    string ResourceType,
    string ResourceId,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions,
    TelemetryDelivery Delivery,
    TelemetryBindingDeclarationIdentity? Declared = null
);

public sealed record RemoveTelemetryBindingCommand(
    string TenantId,
    string ResourceType,
    string ResourceId,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions
);

public sealed record TelemetryBindingRemoved;

public sealed record TelemetryBindingMissing;

public sealed record TelemetryBindingRevisionChanged;

/// <summary>A GitOps source manages the binding, so it changes only through Git.</summary>
public sealed record TelemetryBindingGitOwned;

/// <summary>The resource's type is not registered as <c>BindableTelemetryResource</c>.</summary>
public sealed record TelemetryResourceUnsupported;

/// <summary>The resource was deleted after the caller was authorized.</summary>
public sealed record TelemetryResourceUnavailable;

public union SetTelemetryBindingWriteOutcome(
    TelemetryBinding,
    TelemetryResourceUnsupported,
    TelemetryResourceUnavailable,
    TelemetryBindingRevisionChanged,
    TelemetryBindingGitOwned,
    TelemetryDestinationMissing,
    ActorDeclined);

public union RemoveTelemetryBindingWriteOutcome(
    TelemetryBindingRemoved,
    TelemetryBindingMissing,
    TelemetryBindingRevisionChanged,
    TelemetryBindingGitOwned,
    ActorDeclined);

/// <summary>
///     Changes of one resource's binding. The binding, its event and its audit record commit together, after the
///     resource's registration and the destination were fenced against their deletion.
/// </summary>
public sealed class TelemetryBindingWrites(
    IMongoCollection<TelemetryBinding> bindings,
    BindableTelemetryResources bindable,
    CommandTransactions transactions,
    FenceRegisteredResource fenceResource,
    TelemetryDestinationReferences references,
    TelemetryGitOwnership ownership,
    StoreOutboxWrites outbox,
    IActorTransaction actor,
    TimeProvider clock
)
{
    public async Task<SetTelemetryBindingWriteOutcome> SetAsync(
        SetTelemetryBindingCommand command,
        CancellationToken ct)
    {
        if (!bindable.Contains(command.ResourceType))
            return new TelemetryResourceUnsupported();

        return await transactions.InvokeOutcomeAsync<SetTelemetryBindingWriteOutcome>(
            async (transaction, token) =>
            {
                var session = transaction.Session;
                if (await actor.EnterAsync(session, token) is ActorDeclined notEntered)
                    return transaction.Abort(notEntered);

                // The fence also puts concurrent changes of one resource's binding in order.
                if (await FenceAsync(command.TenantId, command.ResourceType, command.ResourceId, session, token) is not
                    { } resource)
                    return transaction.Abort(new TelemetryResourceUnavailable());

                var current = await LoadAsync(
                    command.TenantId,
                    command.ResourceType,
                    command.ResourceId,
                    session,
                    token);
                if (current is not null && !await AllowsChangeAsync(current, session, token))
                    return transaction.Abort(new TelemetryBindingGitOwned());
                if (command.ExpectedVersions?.Contains(TelemetryChoiceVersions.Of(current, command.ResourceId)) ==
                    false)
                    return transaction.Abort(new TelemetryBindingRevisionChanged());

                TelemetryDestination? destination = null;
                if (command.Delivery is DestinationDelivery delivery)
                {
                    destination = await references.FenceAsync(command.TenantId, delivery.DestinationId, session, token);
                    if (destination is null)
                        return transaction.Abort(new TelemetryDestinationMissing());
                }

                var now = clock.GetUtcNow().UtcDateTime;
                var changed = current?.ChangeDelivery(command.Delivery, now) ?? TelemetryBindingFactory.Create(
                    new TelemetryBindingFactory.Resource(
                        command.TenantId,
                        resource.ResourceGroupId,
                        command.ResourceType,
                        command.ResourceId),
                    command.Delivery,
                    command.Declared?.Name,
                    new TelemetryBindingFactory.CreateOptions(
                        command.Declared?.Id ?? ObjectId.GenerateNewId().ToString(),
                        now));
                var unchanged = ReferenceEquals(changed, current);
                if (!unchanged)
                {
                    if (current is null)
                        await bindings.InsertOneAsync(session, changed, cancellationToken: token);
                    else if ((await bindings.ReplaceOneAsync(
                                 session,
                                 TelemetryBindingFilters.AtRevision(current),
                                 changed,
                                 cancellationToken: token)).MatchedCount != 1)
                        return transaction.Abort(new TelemetryBindingRevisionChanged());
                    await outbox(session, [EffectiveTelemetryNotifications.Changed(changed)], token);
                }

                var mutation = unchanged
                    ? new ActorMutation(command.TenantId, [])
                    : TelemetryBindingAudit.Set(resource, current, changed, destination);
                return await actor.CompleteAsync(mutation, session, token) is ActorDeclined notCompleted
                    ? transaction.Abort(notCompleted)
                    : transaction.Commit(changed);
            },
            ct);
    }

    public Task<RemoveTelemetryBindingWriteOutcome> RemoveAsync(
        RemoveTelemetryBindingCommand command,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<RemoveTelemetryBindingWriteOutcome>(
        async (transaction, token) =>
        {
            var session = transaction.Session;
            if (await actor.EnterAsync(session, token) is ActorDeclined notEntered)
                return transaction.Abort(notEntered);

            // Without a registration the resource is gone, and its cleanup removes the binding.
            if (await FenceAsync(command.TenantId, command.ResourceType, command.ResourceId, session, token) is not
                    { } resource || await LoadAsync(
                    command.TenantId,
                    command.ResourceType,
                    command.ResourceId,
                    session,
                    token) is not { } current)
                return transaction.Abort(new TelemetryBindingMissing());
            if (!await AllowsChangeAsync(current, session, token))
                return transaction.Abort(new TelemetryBindingGitOwned());
            if (command.ExpectedVersions?.Contains(TelemetryChoiceVersions.Of(current, command.ResourceId)) == false ||
                (await bindings.DeleteOneAsync(
                    session,
                    TelemetryBindingFilters.AtRevision(current),
                    cancellationToken: token)).DeletedCount != 1)
                return transaction.Abort(new TelemetryBindingRevisionChanged());

            await outbox(session, [EffectiveTelemetryNotifications.Changed(current)], token);
            return await actor.CompleteAsync(TelemetryBindingAudit.Removed(resource), session, token) is ActorDeclined
                notCompleted
                ? transaction.Abort(notCompleted)
                : transaction.Commit(new TelemetryBindingRemoved());
        },
        ct);

    private Task<bool> AllowsChangeAsync(
        TelemetryBinding binding,
        IClientSessionHandle session,
        CancellationToken ct) => ownership.AllowsChangeAsync(
        new AuthorizeGitResourceMutationRequest(binding.TenantId, TelemetryDeclarationKinds.Binding, binding.Id),
        session,
        ct);

    private Task<RegisteredResource?> FenceAsync(
        string tenantId,
        string resourceType,
        string resourceId,
        IClientSessionHandle session,
        CancellationToken ct) => fenceResource(
        new FenceRegisteredResourceRequest(tenantId, ResourceTypeId.Create(resourceType), resourceId),
        session,
        ct);

    private async Task<TelemetryBinding?> LoadAsync(
        string tenantId,
        string resourceType,
        string resourceId,
        IClientSessionHandle session,
        CancellationToken ct) => await bindings
        .Find(session, TelemetryBindingFilters.ForResource(tenantId, resourceType, resourceId))
        .FirstOrDefaultAsync(ct);
}
