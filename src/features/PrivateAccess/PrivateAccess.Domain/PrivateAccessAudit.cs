// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;

namespace Pole.Features.PrivateAccess.Domain;

public sealed record PrivateAccessAudit(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string GrantId,
    string? SessionId,
    string ActorUserId,
    DateTime AtUtc,
    DateTime ExpiresAtUtc,
    PrivateAccessAuditState State
) : ITenantOwned;

public static class PrivateAccessAuditFactory
{
    public static PrivateAccessAudit Create(
        string tenantId,
        string grantId,
        string? sessionId,
        string actorUserId,
        DateTime atUtc,
        DateTime expiresAtUtc,
        PrivateAccessAuditState state)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(grantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorUserId);
        ArgumentNullException.ThrowIfNull(state);
        if (atUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Audit time must be UTC.", nameof(atUtc));
        if (expiresAtUtc.Kind != DateTimeKind.Utc || expiresAtUtc <= atUtc)
            throw new ArgumentException("Audit expiry must be a UTC time after the record.", nameof(expiresAtUtc));
        // Only a refused session issue has no session yet.
        var requiresSession = state is not PrivateAccessSessionIssueDeniedAudit;
        if (requiresSession == string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Audit session identity does not match its state.", nameof(sessionId));

        return new PrivateAccessAudit(
            ObjectId.GenerateNewId().ToString(),
            tenantId,
            grantId,
            sessionId,
            actorUserId,
            atUtc,
            expiresAtUtc,
            state);
    }
}

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(
    typeof(PrivateAccessSessionIssuedAudit),
    typeof(PrivateAccessSessionIssueDeniedAudit),
    typeof(PrivateAccessSessionRedeemedAudit),
    typeof(PrivateAccessSessionDeniedAudit),
    typeof(PrivateAccessSessionStartedAudit),
    typeof(PrivateAccessSessionClosedAudit),
    typeof(PrivateAccessCleanupClaimedAudit),
    typeof(PrivateAccessCleanupCompletedAudit))]
public closed record PrivateAccessAuditState;

[BsonDiscriminator("SessionIssued")]
public sealed record PrivateAccessSessionIssuedAudit : PrivateAccessAuditState;

[BsonDiscriminator("SessionIssueDenied")]
public sealed record PrivateAccessSessionIssueDeniedAudit(
    [property: BsonRepresentation(BsonType.String)]
    PrivateAccessAuditReason Reason
) : PrivateAccessAuditState;

[BsonDiscriminator("SessionRedeemed")]
public sealed record PrivateAccessSessionRedeemedAudit : PrivateAccessAuditState;

[BsonDiscriminator("SessionDenied")]
public sealed record PrivateAccessSessionDeniedAudit : PrivateAccessAuditState;

[BsonDiscriminator("SessionStarted")]
public sealed record PrivateAccessSessionStartedAudit : PrivateAccessAuditState;

[BsonDiscriminator("SessionClosed")]
public sealed record PrivateAccessSessionClosedAudit : PrivateAccessAuditState;

[BsonDiscriminator("CleanupClaimed")]
public sealed record PrivateAccessCleanupClaimedAudit : PrivateAccessAuditState;

[BsonDiscriminator("CleanupCompleted")]
public sealed record PrivateAccessCleanupCompletedAudit : PrivateAccessAuditState;

public enum PrivateAccessAuditReason
{
    GrantUnavailable,
    SubjectMismatch,
    MembershipRequired,
    DeploymentUnavailable,
    EndpointUnavailable,
    BindingChanged,
}
