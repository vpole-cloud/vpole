// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Tokens;

public delegate Task PersistIssuedWebServiceDeploymentToken(
    WebServiceDeploymentToken token,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistIssuedWebServiceDeploymentToken(
    IMongoCollection<WebServiceDeploymentToken> tokens
)
{
    public Task InvokeAsync(
        WebServiceDeploymentToken token,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        WebServicePersistenceGuards.EnsureTransaction(session, "Deployment token issue");
        return tokens.InsertOneAsync(session, token, cancellationToken: cancellationToken);
    }
}
