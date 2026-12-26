// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Tokens;

public sealed record WebServiceDeploymentTokenNotFound(
    string TokenId
);

/// <summary>This request revoked the token.</summary>
public sealed record WebServiceDeploymentTokenRevoked(
    WebServiceDeploymentToken Token
);

/// <summary>An earlier request revoked the token; its revocation details are unchanged.</summary>
public sealed record WebServiceDeploymentTokenAlreadyRevoked;

public union RevokeWebServiceDeploymentTokenResult(
    WebServiceDeploymentTokenRevoked,
    WebServiceDeploymentTokenAlreadyRevoked,
    WebServiceDeploymentTokenNotFound);

public sealed record RevokeWebServiceDeploymentTokenCommand(
    string TenantId,
    string WebServiceId,
    string TokenId,
    string RevokedByUserId,
    DateTime RevokedAtUtc
);

public delegate Task<RevokeWebServiceDeploymentTokenResult> RevokeWebServiceDeploymentTokenOutcome(
    RevokeWebServiceDeploymentTokenCommand command,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

internal sealed class MongoRevokeWebServiceDeploymentToken(
    IMongoCollection<WebServiceDeploymentToken> tokens
)
{
    public async Task<RevokeWebServiceDeploymentTokenResult> InvokeOutcomeAsync(
        RevokeWebServiceDeploymentTokenCommand command,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        WebServicePersistenceGuards.EnsureTransaction(session, "Deployment token revocation");
        var revoked = await tokens.FindOneAndUpdateAsync(
            session,
            WebServiceDeploymentTokenFilters.ActiveById(command.TenantId, command.WebServiceId, command.TokenId),
            Builders<WebServiceDeploymentToken>.Update
                .Set(item => item.RevokedAtUtc, command.RevokedAtUtc)
                .Set(item => item.RevokedByUserId, command.RevokedByUserId),
            new FindOneAndUpdateOptions<WebServiceDeploymentToken> { ReturnDocument = ReturnDocument.After },
            cancellationToken);
        if (revoked is not null)
            return new WebServiceDeploymentTokenRevoked(revoked);

        var exists = await tokens.Find(
                session,
                WebServiceDeploymentTokenFilters.ById(command.TenantId, command.WebServiceId, command.TokenId))
            .AnyAsync(cancellationToken);
        return exists
            ? new WebServiceDeploymentTokenAlreadyRevoked()
            : new WebServiceDeploymentTokenNotFound(command.TokenId);
    }
}
