// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Configuration;

public sealed record AdoptedWebServicePlacementBound;

public union BindAdoptedWebServicePlacementOutcome(AdoptedWebServicePlacementBound, WebServiceUpdateConflict);

/// <summary>
///     Stores the names of the placement from the manifest that adopts the service. It is a step of the adoption, which
///     owns the transaction and has checked and fenced the service, and not a command: nobody else can send it.
/// </summary>
public delegate Task<BindAdoptedWebServicePlacementOutcome> BindAdoptedWebServicePlacement(
    WebService adopted,
    WebServiceDeclaredPlacement placement,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

internal sealed class MongoBindAdoptedWebServicePlacement(
    IMongoCollection<WebService> webServices
)
{
    public async Task<BindAdoptedWebServicePlacementOutcome> InvokeAsync(
        WebService adopted,
        WebServiceDeclaredPlacement placement,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        WebServicePersistenceGuards.EnsureTransaction(session, "Web service adoption");
        var result = await webServices.UpdateOneAsync(
            session,
            WebServiceFilters.AtPlanningVersion(adopted),
            Builders<WebService>.Update
                .Set(item => item.DeclaredPlacement, adopted.BindDeclaredPlacement(placement).DeclaredPlacement)
                .Inc(item => item.PlanningFence, 1),
            cancellationToken: cancellationToken);
        return result.ModifiedCount == 1
            ? new AdoptedWebServicePlacementBound()
            : new WebServiceUpdateConflict(adopted.Id);
    }
}
