// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Queries;

public delegate Task<WebService?> LoadWebServiceByName(
    string tenantId,
    string name,
    CancellationToken cancellationToken);

/// <summary>
///     Reads a service again inside the transaction that changes it. Null when it is gone or has another revision. A
///     Git actor moves the planning fence when it enters the transaction, so the replacement needs this value.
/// </summary>
public delegate Task<WebService?> ReloadWebService(
    WebService read,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

internal sealed class MongoLoadWebServiceForCommand(
    IMongoCollection<WebService> webServices
)
{
    public async Task<WebService?> LoadAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken) => await webServices
        .Find(WebServiceFilters.ByTechnicalName(tenantId, name))
        .FirstOrDefaultAsync(cancellationToken);

    public async Task<WebService?> ReloadAsync(
        WebService read,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        WebServicePersistenceGuards.EnsureTransaction(session, "A repeated web service read");
        return await webServices.Find(session, WebServiceFilters.AtRevision(read))
            .FirstOrDefaultAsync(cancellationToken);
    }
}
