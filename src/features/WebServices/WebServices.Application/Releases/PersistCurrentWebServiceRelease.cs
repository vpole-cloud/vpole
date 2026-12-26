// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Events.Abstractions;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;
using Pole.Features.WebServices.Events;

namespace Pole.Features.WebServices.Application.Releases;

public delegate Task PersistCurrentWebServiceRelease(
    IClientSessionHandle session,
    WebServiceRelease release,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistCurrentWebServiceRelease(
    IMongoCollection<WebServiceRelease> releases,
    StoreOutboxWrites storeOutboxWrites
)
{
    public async Task InvokeAsync(
        IClientSessionHandle session,
        WebServiceRelease release,
        CancellationToken cancellationToken = default)
    {
        WebServicePersistenceGuards.EnsureTransaction(session, "Web service release persistence");
        var pending = WebServiceReleaseFilters.PendingForWebService(release.TenantId, release.WebServiceId);
        var supersededIds
            = await releases.Find(session, pending).Project(item => item.Id).ToListAsync(cancellationToken);
        if (supersededIds.Count > 0)
        {
            await releases.UpdateManyAsync(
                session,
                pending,
                Builders<WebServiceRelease>.Update
                    .Set(item => item.Outcome, WebServiceReleaseOutcome.Superseded)
                    .Set(item => item.CompletedAtUtc, release.RequestedAtUtc)
                    .Set(item => item.FailureMessage, null),
                cancellationToken: cancellationToken);
            await storeOutboxWrites(
                session,
                supersededIds.Select(id => OutboxWrite.Create(
                        new WebServiceReleaseSupersededEvent(
                            id,
                            release.WebServiceId,
                            release.Id,
                            EventCore.Create(release.TenantId))))
                    .ToArray(),
                cancellationToken);
        }

        await releases.InsertOneAsync(session, release, cancellationToken: cancellationToken);
    }
}
