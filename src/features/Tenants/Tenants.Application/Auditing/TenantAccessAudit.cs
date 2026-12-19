// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Auditing;

/// <summary>
///     Audit actions of tenant membership and invitations, visible only to administrators. Members and
///     invitations belong to the tenant, not to a resource group, and are named by their email address.
///     Invitation tokens are never recorded.
/// </summary>
internal static class TenantAccessAudit
{
    public const string MemberNamespace = "pole/tenant-member";
    public const string MemberRoleChanged = MemberNamespace + ".role-changed";
    public const string MemberRemoved = MemberNamespace + ".removed";

    private const string ResourceGroupNamespace = "pole/resource-group";

    public const string InvitationNamespace = "pole/tenant-invitation";
    public const string InvitationCreated = InvitationNamespace + ".created";
    public const string InvitationUpdated = InvitationNamespace + ".updated";
    public const string InvitationResent = InvitationNamespace + ".resent";
    public const string InvitationRevoked = InvitationNamespace + ".revoked";
    public const string InvitationAccepted = InvitationNamespace + ".accepted";

    public const string RoleField = "role";

    /// <summary>The roles in single groups that the action changed, as <c>groupId: Role</c>.</summary>
    public const string ResourceGroupRolesField = "resourceGroupRoles";

    /// <summary>Ends the roles assigned in a resource group after the group is deleted.</summary>
    public static readonly AuditActor ResourceGroupDeletion = new AuditSystemActor("pole/resource-group-deletion");

    public static TenantAuditActions MemberActions { get; } = new(
        MemberNamespace,
        [
            new TenantAuditAction(
                MemberRoleChanged,
                AuditVisibility.Administrators,
                [RoleField, ResourceGroupRolesField]),
            new TenantAuditAction(
                MemberRemoved,
                AuditVisibility.Administrators,
                [RoleField, ResourceGroupRolesField]),
        ]);

    public static TenantAuditActions InvitationActions { get; } = new(
        InvitationNamespace,
        [
            new TenantAuditAction(InvitationCreated, AuditVisibility.Administrators, [RoleField]),
            new TenantAuditAction(InvitationUpdated, AuditVisibility.Administrators, [RoleField]),
            new TenantAuditAction(InvitationResent, AuditVisibility.Administrators, []),
            new TenantAuditAction(InvitationRevoked, AuditVisibility.Administrators, []),
            new TenantAuditAction(InvitationAccepted, AuditVisibility.Administrators, [RoleField]),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AppendTenantAuditRecordRequest RoleChangedRecord(
        TenantMember before,
        TenantMember after,
        AuditActor actor) => new(
        after.TenantId,
        MemberRoleChanged,
        actor,
        [Subject(after)],
        [AuditChange.WithValues(RoleField, before.Role?.ToString(), after.Role?.ToString())]);

    public static AppendTenantAuditRecordRequest RemovedRecord(TenantMember member, AuditActor actor) => new(
        member.TenantId,
        MemberRemoved,
        actor,
        [Subject(member)],
        RemovedRoles(member));

    /// <summary>The member held a role only in a deleted group, so the membership ended with it.</summary>
    public static AppendTenantAuditRecordRequest RemovedWithGroupRecord(
        TenantMember member,
        string resourceGroupId,
        string resourceGroupName) => new(
        member.TenantId,
        MemberRemoved,
        ResourceGroupDeletion,
        [Subject(member), GroupSubject(resourceGroupId, resourceGroupName)],
        RemovedRoles(member));

    /// <summary>The member's role in a deleted group ended; the membership keeps its other roles.</summary>
    public static AppendTenantAuditRecordRequest GroupRoleEndedRecord(
        TenantMember before,
        TenantMember after,
        string resourceGroupId,
        string resourceGroupName) => new(
        after.TenantId,
        MemberRoleChanged,
        ResourceGroupDeletion,
        [Subject(after), GroupSubject(resourceGroupId, resourceGroupName)],
        [GroupRolesChange(before.ResourceGroupRoles, after.ResourceGroupRoles)]);

    private static IReadOnlyList<AuditChange> RemovedRoles(TenantMember member) =>
    [
        .. member.Role is { } role ? [AuditChange.WithValues(RoleField, role.ToString(), null)] : Array.Empty<AuditChange>(),
        .. member.ResourceGroupRoles.IsEmpty ? Array.Empty<AuditChange>() : [GroupRolesChange(member.ResourceGroupRoles, [])],
    ];

    private static AuditChange GroupRolesChange(
        ImmutableList<TenantMemberGroupRole> before,
        ImmutableList<TenantMemberGroupRole> after) => AuditChange.WithValues(
        ResourceGroupRolesField,
        Describe(before.Except(after)),
        Describe(after.Except(before)));

    private static string? Describe(IEnumerable<TenantMemberGroupRole> roles)
    {
        var described = string.Join(
            ", ",
            roles.OrderBy(role => role.ResourceGroupId, StringComparer.Ordinal)
                .Select(role => $"{role.ResourceGroupId}: {role.Role}"));
        return described.Length == 0 ? null : described;
    }

    private static AuditSubject GroupSubject(string id, string name) => new(ResourceGroupNamespace, id, name, id);

    public static AppendTenantAuditRecordRequest InvitationCreatedRecord(
        TenantInvitation invitation,
        AuditActor actor) => new(
        invitation.TenantId,
        InvitationCreated,
        actor,
        [Subject(invitation)],
        [AuditChange.WithValues(RoleField, null, invitation.Role.ToString())]);

    /// <summary>
    ///     A role change of a pending invitation; an update that keeps the role only issues a new link, so it
    ///     is recorded as a resend.
    /// </summary>
    public static AppendTenantAuditRecordRequest InvitationRotatedRecord(
        TenantInvitation before,
        TenantInvitation after,
        AuditActor actor) => before.Role == after.Role
        ? new(after.TenantId, InvitationResent, actor, [Subject(after)], [])
        : new(
            after.TenantId,
            InvitationUpdated,
            actor,
            [Subject(after)],
            [AuditChange.WithValues(RoleField, before.Role.ToString(), after.Role.ToString())]);

    public static AppendTenantAuditRecordRequest InvitationRevokedRecord(
        TenantInvitation invitation,
        AuditActor actor) => new(invitation.TenantId, InvitationRevoked, actor, [Subject(invitation)], []);

    /// <summary>
    ///     The accepting user is the actor; the member is named after the invitation. A new member records their
    ///     role; an existing member records the tenant-wide role an Owner-recovery invitation replaced, none for a
    ///     member of selected resource groups only, and no change when they keep their role.
    /// </summary>
    public static AppendTenantAuditRecordRequest InvitationAcceptedRecord(
        TenantInvitation invitation,
        TenantMember member,
        bool changesRole,
        TenantRole? replacedRole,
        AuditActor actor) => new(
        invitation.TenantId,
        InvitationAccepted,
        actor,
        [Subject(invitation), Subject(member)],
        changesRole
            ? [AuditChange.WithValues(RoleField, replacedRole?.ToString(), member.Role?.ToString())]
            : []);

    public static AuditSubject Subject(TenantMember member) => new(MemberNamespace, member.Id, member.Email, null);

    public static AuditSubject Subject(TenantInvitation invitation) =>
        new(InvitationNamespace, invitation.Id, invitation.Email, null);
}
