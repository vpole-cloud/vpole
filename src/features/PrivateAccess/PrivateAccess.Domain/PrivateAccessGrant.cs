// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;

namespace Pole.Features.PrivateAccess.Domain;

/// <summary>
///     A member's access to one endpoint of a resource deployment. <see cref="ResourceGroupId" /> is the resource's
///     group when the grant was created; it never changes and authorizes reading the grant and opening sessions.
/// </summary>
public sealed record PrivateAccessGrant(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string ResourceGroupId,
    string SubjectUserId,
    string ResourceType,
    string ResourceId,
    string ResourceDeploymentId,
    string EndpointId,
    string CreatedByUserId,
    DateTime CreatedAtUtc,
    DateTime ExpiresAtUtc,
    long Revision,
    long ReferenceFence,
    PrivateAccessGrantState State
) : IResourceGroupOwned
{
    public bool IsActive(DateTime nowUtc) => State is ActivePrivateAccessGrant && ExpiresAtUtc > nowUtc;

    /// <summary>Ends the grant; <paramref name="actorUserId" /> is null when it ends with its subject's membership.</summary>
    public PrivateAccessGrant Revoke(string? actorUserId, DateTime nowUtc) => State is RevokedPrivateAccessGrant
        ? this
        : this with
        {
            State = new RevokedPrivateAccessGrant(nowUtc, actorUserId),
            Revision = checked(Revision + 1),
        };
}

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(typeof(ActivePrivateAccessGrant), typeof(RevokedPrivateAccessGrant))]
public closed record PrivateAccessGrantState;

[BsonDiscriminator("Active")]
public sealed record ActivePrivateAccessGrant : PrivateAccessGrantState;

[BsonDiscriminator("Revoked")]
public sealed record RevokedPrivateAccessGrant(
    DateTime RevokedAtUtc,
    string? RevokedByUserId
) : PrivateAccessGrantState;

public static class PrivateAccessGrantFactory
{
    public static PrivateAccessGrant Create(
        string tenantId,
        string resourceGroupId,
        string subjectUserId,
        string resourceType,
        string resourceId,
        string deploymentId,
        string endpointId,
        string actorUserId,
        DateTime nowUtc,
        DateTime expiresAtUtc)
    {
        if (expiresAtUtc <= nowUtc)
            throw new ArgumentOutOfRangeException(nameof(expiresAtUtc));
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceGroupId);
        return new PrivateAccessGrant(
            ObjectId.GenerateNewId().ToString(),
            tenantId,
            resourceGroupId,
            subjectUserId,
            resourceType,
            resourceId,
            deploymentId,
            endpointId,
            actorUserId,
            nowUtc,
            expiresAtUtc,
            1,
            0,
            new ActivePrivateAccessGrant());
    }
}
