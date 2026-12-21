// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.PrivateAccess.Application.Mongo;
using Pole.Features.PrivateAccess.Domain;
using Pole.ResultType;

namespace Pole.Features.PrivateAccess.Application.Grants;

public sealed record RevokeGrantsOfEndedMembershipRequest(
    string TenantId,
    string UserId,
    DateTime EndedAtUtc
);

/// <summary>
///     Revokes the user's active grants issued before their membership ended. A user who joined again keeps only the
///     grants issued since. A repeat finds nothing to revoke.
/// </summary>
public delegate Task RevokeGrantsOfEndedMembership(
    RevokeGrantsOfEndedMembershipRequest request,
    CancellationToken cancellationToken = default);

internal sealed class MongoRevokeGrantsOfEndedMembership(
    IMongoCollection<PrivateAccessGrant> grants,
    CompletePrivateAccessGrantRevocations completeRevocations,
    RunMongoOutcomeTransaction<Unit> transactions,
    TimeProvider timeProvider
)
{
    public Task InvokeAsync(
        RevokeGrantsOfEndedMembershipRequest request,
        CancellationToken cancellationToken = default) => transactions(
        async (transaction, ct) =>
        {
            var issued = await grants.Find(
                    transaction.Session,
                    PrivateAccessFilters.OwnActiveGrantsIssuedUntil(
                        request.TenantId,
                        request.UserId,
                        request.EndedAtUtc,
                        timeProvider.GetUtcNow().UtcDateTime))
                .ToListAsync(ct);
            await completeRevocations(
                new CompletePrivateAccessGrantRevocationsRequest(
                    request.TenantId,
                    issued,
                    null,
                    PrivateAccessGrantAudit.MembershipEnd),
                transaction.Session,
                ct);
            return transaction.Commit(Unit.Value);
        },
        cancellationToken);
}
