// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.Audit.Contracts;
using Pole.Features.Domains.Domain;

namespace Pole.Features.Domains.Application.Auditing;

/// <summary>
///     Managed domain zone audit actions. A zone belongs to the tenant, not to a resource group, and is
///     named by its technical name. Platform-generated zones are created and removed automatically and
///     are never recorded.
/// </summary>
internal static class DomainZoneAudit
{
    public const string Namespace = "pole/domain-zone";
    public const string Created = Namespace + ".created";
    public const string Deleted = Namespace + ".deleted";

    public const string DomainField = "domain";
    public const string LabelField = "label";

    private static readonly string[] ValueFields = [DomainField, LabelField];

    public static TenantAuditActions Actions { get; } = new(
        Namespace,
        [
            new TenantAuditAction(Created, AuditVisibility.ResourceReaders, ValueFields),
            new TenantAuditAction(Deleted, AuditVisibility.ResourceReaders, []),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AuditActor GitOps(string sourceId, string runId) => AuditSourceTypes.GitOpsRun(sourceId, runId);

    public static AppendTenantAuditRecordRequest CreatedRecord(TenantDomainZone zone, AuditActor actor) => new(
        zone.TenantId,
        Created,
        actor,
        [Subject(zone)],
        [
            AuditChange.WithValues(DomainField, null, zone.Domain),
            AuditChange.WithValues(LabelField, null, zone.Label),
        ]);

    public static AppendTenantAuditRecordRequest DeletedRecord(TenantDomainZone zone, AuditActor actor) =>
        new(zone.TenantId, Deleted, actor, [Subject(zone)], []);

    private static AuditSubject Subject(TenantDomainZone zone) => new(
        Namespace,
        zone.Id,
        zone.Identity is NamedDomainIdentity named ? named.TechnicalName : zone.Domain,
        null);
}
