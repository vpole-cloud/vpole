// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Contracts;
using Pole.Features.StorageProfiles.Domain;

namespace Pole.Features.StorageProfiles.Application.Auditing;

/// <summary>
///     Platform audit actions of the storage-profile catalog. A profile is named by its display name. Its
///     description, target mappings, allowed resource types and tenant access are recorded by field name only;
///     the other settings with their values. The media type and performance tier are fixed at creation, so only
///     <see cref="Created" /> records them. Demoting a previous default is an <see cref="Updated" /> record of
///     that profile in the same transaction. An unchanged update records nothing.
/// </summary>
internal static class StorageProfileAudit
{
    public const string Namespace = "pole/storage-profile";
    public const string Created = Namespace + ".created";
    public const string Updated = Namespace + ".updated";
    public const string Deleted = Namespace + ".deleted";

    private static readonly string[] PolicyValueFields =
        ["displayName", "isEnabled", "isDefault", "sizeLimits.minSizeGb", "sizeLimits.maxSizeGb"];

    private static readonly string[] FixedValueFields = ["mediaType", "performanceTier"];

    public static PlatformAuditActions Actions { get; } = new(
        Namespace,
        [
            new PlatformAuditAction(Created, [.. PolicyValueFields, .. FixedValueFields]),
            new PlatformAuditAction(Updated, PolicyValueFields),
            new PlatformAuditAction(Deleted, []),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AppendPlatformAuditRecordRequest CreatedRecord(StorageProfile profile, AuditActor actor) => new(
        Created,
        actor,
        [Subject(profile)],
        Changes(null, profile));

    /// <summary>The update record, or null when no recorded field changed.</summary>
    public static AppendPlatformAuditRecordRequest? UpdatedRecord(
        StorageProfile current,
        StorageProfile replacement,
        AuditActor actor)
    {
        var changes = Changes(current, replacement);
        return changes.Count == 0 ? null : new(Updated, actor, [Subject(replacement)], changes);
    }

    public static AppendPlatformAuditRecordRequest DeletedRecord(StorageProfile profile, AuditActor actor) =>
        new(Deleted, actor, [Subject(profile)], []);

    /// <summary>One <see cref="Updated" /> record per profile that stopped being the default.</summary>
    public static async Task AppendDemotionsAsync(
        AppendPlatformAuditRecord append,
        IEnumerable<(StorageProfile Before, StorageProfile After)> demoted,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        foreach (var (before, after) in demoted)
            if (UpdatedRecord(before, after, actor) is { } record)
                await append(record, session, cancellationToken);
    }

    private static AuditSubject Subject(StorageProfile profile) =>
        new(Namespace, profile.Id, profile.DisplayName, null);

    private static List<AuditChange> Changes(StorageProfile? before, StorageProfile after)
    {
        var changes = new List<AuditChange>();
        Value("displayName", before?.DisplayName, after.DisplayName);
        Value("isEnabled", Flag(before?.IsEnabled), Flag(after.IsEnabled));
        Value("isDefault", Flag(before?.IsDefault), Flag(after.IsDefault));
        Value("mediaType", before?.MediaType.ToString(), after.MediaType.ToString());
        Value("performanceTier", before?.PerformanceTier.ToString(), after.PerformanceTier.ToString());
        Value("sizeLimits.minSizeGb", Size(before?.SizeLimits?.MinSizeGb), Size(after.SizeLimits?.MinSizeGb));
        Value("sizeLimits.maxSizeGb", Size(before?.SizeLimits?.MaxSizeGb), Size(after.SizeLimits?.MaxSizeGb));
        Named("description", before?.Description ?? "", after.Description);
        Named(
            "targetMappings",
            Key(before?.TargetMappings.Select(mapping => $"{mapping.DeploymentTargetId}={mapping.StorageClassName}")),
            Key(after.TargetMappings.Select(mapping => $"{mapping.DeploymentTargetId}={mapping.StorageClassName}")));
        Named(
            "allowedResourceTypes",
            Key(before?.AllowedResourceTypes.Order(StringComparer.Ordinal)),
            Key(after.AllowedResourceTypes.Order(StringComparer.Ordinal)));
        Named("tenantAccess", TenantAccess(before?.TenantAccess), TenantAccess(after.TenantAccess));
        return changes;

        void Value(
            string field,
            string? old,
            string? current)
        {
            if (!string.Equals(old, current, StringComparison.Ordinal))
                changes.Add(AuditChange.WithValues(field, old, current));
        }

        void Named(
            string field,
            string old,
            string current)
        {
            if (!string.Equals(old, current, StringComparison.Ordinal))
                changes.Add(AuditChange.Named(field));
        }
    }

    private static string? Flag(bool? value) => value?.ToString().ToLowerInvariant();

    private static string? Size(int? sizeGb) => sizeGb?.ToString(CultureInfo.InvariantCulture);

    private static string Key(IEnumerable<string>? items) => items is null ? "" : string.Join('\n', items);

    private static string TenantAccess(StorageProfileTenantAccess? access) => access is null
        ? ""
        : access.Mode + "\n" + Key(access.TenantIds.Order(StringComparer.Ordinal));
}
