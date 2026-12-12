// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Auditing;

/// <summary>
///     Tenant creation, recorded once in the platform log and once in the new tenant's own log, both in the
///     transaction that creates the tenant. Both records name the tenant and its owner; the tenant record is
///     visible only to its administrators.
/// </summary>
internal static class TenantAudit
{
    public const string Namespace = "pole/tenant";
    public const string Created = Namespace + ".created";

    private const string NameField = "name";

    /// <summary>The consumer that creates a user's personal tenant after the user is created.</summary>
    public static readonly AuditActor PersonalTenantProvisioning = new AuditSystemActor("pole/personal-tenants");

    public static PlatformAuditActions PlatformActions { get; } = new(
        Namespace,
        [new PlatformAuditAction(Created, [NameField, TenantAccessAudit.RoleField])]);

    public static TenantAuditActions TenantActions { get; } = new(
        Namespace,
        [new TenantAuditAction(Created, AuditVisibility.Administrators, [NameField, TenantAccessAudit.RoleField])]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AppendPlatformAuditRecordRequest PlatformCreatedRecord(Tenant tenant, AuditActor actor) =>
        new(Created, actor, Subjects(tenant), Changes(tenant));

    public static AppendTenantAuditRecordRequest TenantCreatedRecord(Tenant tenant, AuditActor actor) =>
        new(tenant.Id, Created, actor, Subjects(tenant), Changes(tenant));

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
            AuditChange.WithValues(TenantAccessAudit.RoleField, null, owner.Role.ToString()),
        ]
        : [AuditChange.WithValues(NameField, null, tenant.Name)];

    private static TenantMember? Owner(Tenant tenant) =>
        tenant.Members.FirstOrDefault(member => member.Role == TenantRole.Owner);
}
