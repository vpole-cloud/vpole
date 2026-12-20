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

    private const int MaximumDescribedGroups = 14;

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
            new TenantAuditAction(
                InvitationCreated,
                AuditVisibility.Administrators,
                [RoleField, ResourceGroupRolesField]),
            new TenantAuditAction(
                InvitationUpdated,
                AuditVisibility.Administrators,
                [RoleField, ResourceGroupRolesField]),
            new TenantAuditAction(InvitationResent, AuditVisibility.Administrators, []),
            new TenantAuditAction(InvitationRevoked, AuditVisibility.Administrators, []),
            new TenantAuditAction(
                InvitationAccepted,
                AuditVisibility.Administrators,
                [RoleField, ResourceGroupRolesField]),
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
        RoleChanges(before.Assignment(), after.Assignment()));

    public static AppendTenantAuditRecordRequest RemovedRecord(TenantMember member, AuditActor actor) => new(
        member.TenantId,
        MemberRemoved,
        actor,
        [Subject(member)],
        RoleChanges(member.Assignment(), null));

    /// <summary>The member held a role only in a deleted group, so the membership ended with it.</summary>
    public static AppendTenantAuditRecordRequest RemovedWithGroupRecord(
        TenantMember member,
        string resourceGroupId,
        string resourceGroupName) => new(
        member.TenantId,
        MemberRemoved,
        ResourceGroupDeletion,
        [Subject(member), GroupSubject(resourceGroupId, resourceGroupName)],
        RoleChanges(member.Assignment(), null));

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
        RoleChanges(before.Assignment(), after.Assignment()));

    /// <summary>The fields that differ; null is an access without any role.</summary>
    private static IReadOnlyList<AuditChange> RoleChanges(TenantRoleAssignment? before, TenantRoleAssignment? after)
    {
        return
        [
            .. before?.Role == after?.Role
                ? Array.Empty<AuditChange>()
                : [AuditChange.WithValues(RoleField, before?.Role?.ToString(), after?.Role?.ToString())],
            .. GroupRoleChanges(before, after),
        ];
    }

    /// <summary>One change with the ended and the granted group roles, or none when they are equal.</summary>
    public static IReadOnlyList<AuditChange> GroupRoleChanges(
        TenantRoleAssignment? before,
        TenantRoleAssignment? after)
    {
        var groupsBefore = before?.ResourceGroupRoles ?? [];
        var groupsAfter = after?.ResourceGroupRoles ?? [];
        var ended = Describe(groupsBefore.Except(groupsAfter));
        var granted = Describe(groupsAfter.Except(groupsBefore));
        return ended is null && granted is null
            ? []
            : [AuditChange.WithValues(ResourceGroupRolesField, ended, granted)];
    }

    /// <summary>The audit log drops a value that is too long, so a long list names its first groups and the rest by number.</summary>
    private static string? Describe(IEnumerable<TenantMemberGroupRole> roles)
    {
        var described = roles.OrderBy(role => role.ResourceGroupId, StringComparer.Ordinal)
            .Select(role => $"{role.ResourceGroupId}: {role.Role}")
            .ToArray();
        if (described.Length == 0)
            return null;

        var listed = string.Join(", ", described.Take(MaximumDescribedGroups));
        return described.Length <= MaximumDescribedGroups
            ? listed
            : $"{listed} and {described.Length - MaximumDescribedGroups} more";
    }

    private static AuditSubject GroupSubject(string id, string name) => new(ResourceGroupNamespace, id, name, id);

    public static AppendTenantAuditRecordRequest InvitationCreatedRecord(
        TenantInvitation invitation,
        AuditActor actor) => new(
        invitation.TenantId,
        InvitationCreated,
        actor,
        [Subject(invitation)],
        RoleChanges(null, invitation.Assignment()));

    /// <summary>
    ///     A role change of a pending invitation; an update that keeps the roles only issues a new link, so it
    ///     is recorded as a resend.
    /// </summary>
    public static AppendTenantAuditRecordRequest InvitationRotatedRecord(
        TenantInvitation before,
        TenantInvitation after,
        AuditActor actor) => before.Assignment().IsSameAs(after.Assignment())
        ? new(after.TenantId, InvitationResent, actor, [Subject(after)], [])
        : new(
            after.TenantId,
            InvitationUpdated,
            actor,
            [Subject(after)],
            RoleChanges(before.Assignment(), after.Assignment()));

    public static AppendTenantAuditRecordRequest InvitationRevokedRecord(
        TenantInvitation invitation,
        AuditActor actor) => new(invitation.TenantId, InvitationRevoked, actor, [Subject(invitation)], []);

    /// <summary>A pending invitation's role in a deleted group ended; the invitation keeps its other roles.</summary>
    public static AppendTenantAuditRecordRequest InvitationGroupRoleEndedRecord(
        TenantInvitation before,
        TenantInvitation after,
        string resourceGroupId,
        string resourceGroupName) => new(
        after.TenantId,
        InvitationUpdated,
        ResourceGroupDeletion,
        [Subject(after), GroupSubject(resourceGroupId, resourceGroupName)],
        RoleChanges(before.Assignment(), after.Assignment()));

    /// <summary>A pending invitation offered a role only in a deleted group, so it ended with the group.</summary>
    public static AppendTenantAuditRecordRequest InvitationRevokedWithGroupRecord(
        TenantInvitation invitation,
        string resourceGroupId,
        string resourceGroupName) => new(
        invitation.TenantId,
        InvitationRevoked,
        ResourceGroupDeletion,
        [Subject(invitation), GroupSubject(resourceGroupId, resourceGroupName)],
        []);

    /// <summary>
    ///     The accepting user is the actor; the member is named after the invitation. A new member, without
    ///     <paramref name="before" />, records every role; an existing member records the tenant-wide role that an
    ///     Owner-recovery invitation replaced, and no change when they keep their roles.
    /// </summary>
    public static AppendTenantAuditRecordRequest InvitationAcceptedRecord(
        TenantInvitation invitation,
        TenantRoleAssignment? before,
        TenantMember member,
        AuditActor actor) => new(
        invitation.TenantId,
        InvitationAccepted,
        actor,
        [Subject(invitation), Subject(member)],
        RoleChanges(before, member.Assignment()));

    public static AuditSubject Subject(TenantMember member) => new(MemberNamespace, member.Id, member.Email, null);

    public static AuditSubject Subject(TenantInvitation invitation) =>
        new(InvitationNamespace, invitation.Id, invitation.Email, null);
}
