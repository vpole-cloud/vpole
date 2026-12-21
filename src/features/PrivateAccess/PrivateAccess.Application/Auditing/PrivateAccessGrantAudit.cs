// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Pole.ASP.Helpers;
using Pole.Features.PrivateAccess.Domain;
using Pole.Features.ResourceGroups.Contracts;

namespace Pole.Features.PrivateAccess.Application.Auditing;

/// <summary>
///     Audit actions of Private Access grants, visible only to administrators. The record names the target
///     resource first and the grant second; the granted user is recorded by ID. Session activity stays in
///     the feature's own <see cref="PrivateAccessAudit" /> records.
/// </summary>
internal static class PrivateAccessGrantAudit
{
    public const string Namespace = "pole/private-access-grant";
    public const string Created = Namespace + ".created";
    public const string Revoked = Namespace + ".revoked";

    public const string UserField = "user";
    public const string EndpointField = "endpoint";
    public const string ExpiresAtField = "expiresAt";

    /// <summary>Revokes the grants of a membership that ended.</summary>
    public static readonly AuditActor MembershipEnd = new AuditSystemActor("pole/membership-end");

    public static TenantAuditActions Actions { get; } = new(
        Namespace,
        [
            new TenantAuditAction(
                Created,
                AuditVisibility.Administrators,
                [UserField, EndpointField, ExpiresAtField]),
            new TenantAuditAction(Revoked, AuditVisibility.Administrators, [UserField, EndpointField]),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AppendTenantAuditRecordRequest CreatedRecord(
        PrivateAccessGrant grant,
        RegisteredResource resource,
        AuditActor actor) => new(
        grant.TenantId,
        Created,
        actor,
        Subjects(grant, resource),
        [
            AuditChange.WithValues(UserField, null, grant.SubjectUserId),
            AuditChange.WithValues(EndpointField, null, grant.EndpointId),
            AuditChange.WithValues(
                ExpiresAtField,
                null,
                grant.ExpiresAtUtc.ToString("O", CultureInfo.InvariantCulture)),
        ]);

    /// <summary>A revoked grant whose resource is no longer registered names it by its ID.</summary>
    public static AppendTenantAuditRecordRequest RevokedRecord(
        PrivateAccessGrant grant,
        RegisteredResource? resource,
        AuditActor actor) => new(
        grant.TenantId,
        Revoked,
        actor,
        Subjects(grant, resource),
        [
            AuditChange.WithValues(UserField, grant.SubjectUserId, null),
            AuditChange.WithValues(EndpointField, grant.EndpointId, null),
        ]);

    private static AuditSubject[] Subjects(PrivateAccessGrant grant, RegisteredResource? resource) =>
    [
        new(grant.ResourceType, grant.ResourceId, resource?.DisplayName ?? grant.ResourceId, grant.ResourceGroupId),
        new(Namespace, grant.Id, grant.EndpointId, grant.ResourceGroupId),
    ];
}
