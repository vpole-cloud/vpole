// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text.RegularExpressions;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Contracts;
using Pole.Features.Quotas.Application.Common;
using Pole.Features.Quotas.Domain;

namespace Pole.Features.Quotas.Application.Auditing;

/// <summary>
///     Tenant quota policy changes, recorded once in the platform log and once in the tenant's own log, both in
///     the transaction that stores the policy. Each changed limit is recorded as <c>limits.&lt;quota&gt;</c> with
///     its old and new value, <c>unlimited</c> when the policy sets none. The tenant record is visible only to
///     its administrators. A policy with identical limits records nothing.
/// </summary>
internal static partial class QuotaAudit
{
    public const string Namespace = "pole/tenant-quota";
    public const string Updated = Namespace + ".updated";

    private const string TenantSubjectType = "pole/tenant";
    private const string Unlimited = "unlimited";

    public static PlatformAuditActions PlatformActions(QuotaCatalog catalog) => new(
        Namespace,
        [new PlatformAuditAction(Updated, Fields(catalog))]);

    public static TenantAuditActions TenantActions(QuotaCatalog catalog) => new(
        Namespace,
        [new TenantAuditAction(Updated, AuditVisibility.Administrators, Fields(catalog))]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    /// <summary>
    ///     The changed limits, in quota key order; empty when every limit is unchanged. A stored key that is no
    ///     longer in the catalog has no value field, so its removal is recorded by name only.
    /// </summary>
    public static IReadOnlyList<AuditChange> Changes(
        QuotaCatalog catalog,
        TenantQuotaPolicy? before,
        TenantQuotaPolicy after) => (before?.Limits ?? []).Select(limit => limit.Key)
        .Concat(after.Limits.Select(limit => limit.Key))
        .Distinct()
        .OrderBy(key => key.Value, StringComparer.Ordinal)
        .Select(key => (Key: key, Before: Limit(before, key), After: Limit(after, key)))
        .Where(limit => limit.Before != limit.After)
        .Select(limit => catalog.Definitions.Any(definition => definition.Key == limit.Key)
            ? AuditChange.WithValues(Field(limit.Key), limit.Before, limit.After)
            : AuditChange.Named(Field(limit.Key)))
        .ToArray();

    public static AppendPlatformAuditRecordRequest PlatformRecord(
        TenantIdentity tenant,
        IReadOnlyList<AuditChange> changes,
        AuditActor actor) => new(Updated, actor, [Subject(tenant)], changes);

    public static AppendTenantAuditRecordRequest TenantRecord(
        TenantIdentity tenant,
        IReadOnlyList<AuditChange> changes,
        AuditActor actor) => new(tenant.Id, Updated, actor, [Subject(tenant)], changes);

    private static string[] Fields(QuotaCatalog catalog) =>
        catalog.Definitions.Select(definition => Field(definition.Key)).ToArray();

    /// <summary>A quota key such as <c>CpuMillis</c> becomes the field <c>limits.cpuMillis</c>.</summary>
    private static string Field(QuotaKey key) => PascalCase().IsMatch(key.Value)
        ? $"limits.{char.ToLowerInvariant(key.Value[0])}{key.Value[1..]}"
        : throw new InvalidOperationException($"Quota key '{key.Value}' cannot be recorded as an audit field.");

    private static string Limit(TenantQuotaPolicy? policy, QuotaKey key) =>
        policy?.Limits.FirstOrDefault(limit => limit.Key == key) is { } limit
            ? limit.Value.ToString(CultureInfo.InvariantCulture)
            : Unlimited;

    private static AuditSubject Subject(TenantIdentity tenant) => new(TenantSubjectType, tenant.Id, tenant.Name, null);

    [GeneratedRegex("^[A-Z][A-Za-z0-9]*$")]
    private static partial Regex PascalCase();
}

/// <summary>The tenant a policy belongs to, named for the audit records.</summary>
public sealed record TenantIdentity(
    string Id,
    string Name
);
