// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Invitations;

public sealed record InvitationActor(
    string Subject
);

internal static class InvitationIdentity
{
    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string Slot(string tenantId, string email) => Hash(tenantId + ":" + email);

    public static string CreateToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=')
        .Replace('+', '-')
        .Replace('/', '_');

    public static bool CanGrant(
        Tenant tenant,
        InvitationActor actor,
        TenantRole? role)
    {
        var member = tenant.Members.FirstOrDefault(item => item.UserId == actor.Subject);
        var permissions = TenantsPermissions.Set;
        return member is not null && permissions.Grants(member.Role, TenantsPermissions.MembersManage) &&
            (role != TenantRole.Owner || permissions.Grants(member.Role, TenantsPermissions.OwnersManage));
    }

    /// <summary>
    ///     Whether the invitation's issuer may still grant its role. A member's grant follows their live role; an
    ///     Owner recovery invitation was authorized by the audited platform operation that issued it.
    /// </summary>
    public static bool IssuerCanGrant(Tenant tenant, TenantInvitation invitation) => invitation.IssuerKind switch
    {
        TenantInvitationIssuerKind.Member => CanGrant(
            tenant,
            new InvitationActor(invitation.IssuerId),
            invitation.Role),
        TenantInvitationIssuerKind.PlatformRecovery => invitation.Role == TenantRole.Owner,
        _ => false,
    };
}

public sealed record InvitationNotFound;

public sealed record InvitationForbidden;

public sealed record InvitationAlreadyPending;

public sealed record InvitationRecipientAlreadyMember;

public sealed record InvitationUnavailable;

public sealed record InvitationIdentityMismatch;

public sealed record InvitationIdentityConflict;

public sealed record InvitationEncryptionUnavailable;

public sealed record InvitationRevisionConflict;
