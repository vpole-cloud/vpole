// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Events.Abstractions;
using Pole.Features.ResourceGroups.Application.Mongo;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.ResourceGroups.Events;

namespace Pole.Features.ResourceGroups.Application.ResourceRegistrations;

internal sealed class MongoResourceRegistrationRetention(
    IMongoCollection<ResourceRegistration> registrations,
    StoreOutboxWrites storeOutboxWrites
)
{
    public async Task InvokeAsync(
        RecordResourceRetentionRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("The retention of a resource is recorded in its owner's transaction.");

        // Neither the fence of the registration nor the one of its group: an approved plan compares them.
        var registration = await registrations.FindOneAndUpdateAsync(
            session,
            ResourceRegistrationFilters.ByIdentity(request.TenantId, request.ResourceTypeId, request.ResourceId),
            Builders<ResourceRegistration>.Update.Set(item => item.KeptUntilUtc, request.KeptUntilUtc),
            cancellationToken: cancellationToken);
        if (registration is null)
            return;
        await storeOutboxWrites(
            session,
            [
                OutboxWrite.Create(
                    new ResourceRegistrationUpdatedEvent(
                        registration.ResourceGroupId,
                        registration.ResourceTypeId,
                        registration.ResourceId) { EventCore = EventCore.Create(registration.TenantId) }),
            ],
            cancellationToken);
    }
}
