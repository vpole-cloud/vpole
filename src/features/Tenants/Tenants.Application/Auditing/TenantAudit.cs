// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Auditing;

/// <summary>
///     Tenant creation and Owner recovery, each recorded once in the platform log and once in the tenant's own
///     log, both in the transaction that makes the change. Both records name the tenant and its owner; the tenant
///     record is visible only to its administrators.
/// </summary>
internal static class TenantAudit
{
    public const string Namespace = "pole/tenant";
    public const string Created = Namespace + ".created";
    public const string OwnerRecovered = Namespace + ".owner-recovered";

    private const string NameField = "name";
    private const string ReasonField = "reason";
    private const string InvitationField = "invitation";

    /// <summary>The consumer that creates a user's personal tenant after the user is created.</summary>
    public static readonly AuditActor PersonalTenantProvisioning = new AuditSystemActor("pole/personal-tenants");

    public static PlatformAuditActions PlatformActions { get; } = new(
        Namespace,
        [
            new PlatformAuditAction(Created, [NameField, TenantAccessAudit.RoleField]),
            new PlatformAuditAction(OwnerRecovered, [TenantAccessAudit.RoleField, ReasonField, InvitationField]),
        ]);

    public static TenantAuditActions TenantActions { get; } = new(
        Namespace,
        [
            new TenantAuditAction(Created, AuditVisibility.Administrators, [NameField, TenantAccessAudit.RoleField]),
            new TenantAuditAction(
                OwnerRecovered,
                AuditVisibility.Administrators,
                [TenantAccessAudit.RoleField, ReasonField, InvitationField]),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AppendPlatformAuditRecordRequest PlatformCreatedRecord(Tenant tenant, AuditActor actor) =>
        new(Created, actor, Subjects(tenant), Changes(tenant));

    public static AppendTenantAuditRecordRequest TenantCreatedRecord(Tenant tenant, AuditActor actor) =>
        new(tenant.Id, Created, actor, Subjects(tenant), Changes(tenant));

    /// <summary>
    ///     A platform administrator's Owner recovery: the tenant first, then the promoted member or the Owner
    ///     invitation, with the previous role and the stated reason. A new invitation has no previous role; a
    ///     replaced pending invitation has its own, and an <c>invitation</c> change from <c>Pending</c> to
    ///     <c>Replaced</c>.
    /// </summary>
    public static AppendPlatformAuditRecordRequest PlatformOwnerRecoveredRecord(
        Tenant tenant,
        OwnerRecovery recovery,
        string reason,
        AuditActor actor) => new(
        OwnerRecovered,
        actor,
        [new(Namespace, tenant.Id, tenant.Name, null), recovery.Subject],
        OwnerRecoveredChanges(recovery, reason));

    public static AppendTenantAuditRecordRequest TenantOwnerRecoveredRecord(
        Tenant tenant,
        OwnerRecovery recovery,
        string reason,
        AuditActor actor) => new(
        tenant.Id,
        OwnerRecovered,
        actor,
        [new(Namespace, tenant.Id, tenant.Name, null), recovery.Subject],
        OwnerRecoveredChanges(recovery, reason));

    /// <summary>
    ///     A recovery for a member who already is an Owner: only the platform log records it, with the reason and
    ///     no role change, so every recovery request remains traceable.
    /// </summary>
    public static AppendPlatformAuditRecordRequest PlatformOwnerConfirmedRecord(
        Tenant tenant,
        AuditSubject owner,
        string reason,
        AuditActor actor) => new(
        OwnerRecovered,
        actor,
        [new(Namespace, tenant.Id, tenant.Name, null), owner],
        [AuditChange.WithValues(ReasonField, null, reason)]);

    private static AuditChange[] OwnerRecoveredChanges(OwnerRecovery recovery, string reason) => recovery
        .ReplacedInvitation
        ?
        [
            AuditChange.WithValues(TenantAccessAudit.RoleField, recovery.PreviousRole?.ToString(), nameof(TenantRole.Owner)),
            AuditChange.WithValues(ReasonField, null, reason),
            AuditChange.WithValues(InvitationField, nameof(TenantInvitationStatus.Pending), "Replaced"),
        ]
        :
        [
            AuditChange.WithValues(TenantAccessAudit.RoleField, recovery.PreviousRole?.ToString(), nameof(TenantRole.Owner)),
            AuditChange.WithValues(ReasonField, null, reason),
        ];

    /// <summary>The recovered member or invitation, its previous role and whether a pending invitation was replaced.</summary>
    public sealed record OwnerRecovery(
        AuditSubject Subject,
        TenantRole? PreviousRole,
        bool ReplacedInvitation
    );

    /// <summary>The tenant and its owner; other members are not named, so the subject limit always holds.</summary>
    private static AuditSubject[] Subjects(Tenant tenant) => Owner(tenant) is { } owner
        ?
        [
            new(Namespace, tenant.Id, tenant.Name, null),
            new(TenantAccessAudit.MemberNamespace, owner.Id, owner.Email, null),
        ]
        : [new(Namespace, tenant.Id, tenant.Name, null)];

    /// <summary>The name and the role of the owner, the member who creates the tenant.</summary>
    private static AuditChange[] Changes(Tenant tenant) => Owner(tenant) is { } owner
        ?
        [
            AuditChange.WithValues(NameField, null, tenant.Name),
            AuditChange.WithValues(TenantAccessAudit.RoleField, null, owner.Role?.ToString()),
        ]
        : [AuditChange.WithValues(NameField, null, tenant.Name)];

    private static TenantMember? Owner(Tenant tenant) =>
        tenant.Members.FirstOrDefault(member => member.Role == TenantRole.Owner);
}
