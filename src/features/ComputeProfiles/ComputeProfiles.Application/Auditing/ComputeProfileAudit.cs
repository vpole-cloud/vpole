// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Contracts;
using Pole.Features.ComputeProfiles.Domain;

namespace Pole.Features.ComputeProfiles.Application.Auditing;

/// <summary>
///     Platform audit actions of the compute-profile catalog. A profile is named by its display name. Its
///     description, extended resources, allowed resource types, tenant access and target mappings are recorded
///     by field name only; the other settings with their values. The architecture, resources and extended
///     resources are fixed at creation, so only <see cref="Created" /> records them. Demoting a previous default is an
///     <see cref="Updated" /> record of that profile in the same transaction.
/// </summary>
internal static class ComputeProfileAudit
{
    public const string Namespace = "pole/compute-profile";
    public const string Created = Namespace + ".created";
    public const string Updated = Namespace + ".updated";
    public const string Deleted = Namespace + ".deleted";

    /// <summary>The startup bootstrap of the first default profile.</summary>
    public static readonly AuditActor Bootstrap = new AuditSystemActor("pole/compute-profile-bootstrap");

    private static readonly string[] PolicyValueFields = ["displayName", "isEnabled", "isDefault"];

    private static readonly string[] FixedValueFields =
        ["architecture", "requests.cpu", "requests.memory", "limits.cpu", "limits.memory"];

    public static PlatformAuditActions Actions { get; } = new(
        Namespace,
        [
            new PlatformAuditAction(Created, [.. PolicyValueFields, .. FixedValueFields]),
            new PlatformAuditAction(Updated, PolicyValueFields),
            new PlatformAuditAction(Deleted, []),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AppendPlatformAuditRecordRequest CreatedRecord(ComputeProfile profile, AuditActor actor) => new(
        Created,
        actor,
        [Subject(profile)],
        Changes(null, profile));

    /// <summary>The update record, or null when no recorded field changed.</summary>
    public static AppendPlatformAuditRecordRequest? UpdatedRecord(
        ComputeProfile current,
        ComputeProfile replacement,
        AuditActor actor)
    {
        var changes = Changes(current, replacement);
        return changes.Count == 0 ? null : new(Updated, actor, [Subject(replacement)], changes);
    }

    public static AppendPlatformAuditRecordRequest DeletedRecord(ComputeProfile profile, AuditActor actor) =>
        new(Deleted, actor, [Subject(profile)], []);

    private static AuditSubject Subject(ComputeProfile profile) =>
        new(Namespace, profile.Id, profile.DisplayName, null);

    private static List<AuditChange> Changes(ComputeProfile? before, ComputeProfile after)
    {
        var changes = new List<AuditChange>();
        Value("displayName", before?.DisplayName, after.DisplayName);
        Value("isEnabled", Flag(before?.IsEnabled), Flag(after.IsEnabled));
        Value("isDefault", Flag(before?.IsDefault), Flag(after.IsDefault));
        Value("architecture", before?.Architecture.ToString(), after.Architecture.ToString());
        Value("requests.cpu", Cpu(before?.Resources.Requests), Cpu(after.Resources.Requests));
        Value("requests.memory", Memory(before?.Resources.Requests), Memory(after.Resources.Requests));
        Value("limits.cpu", Cpu(before?.Resources.Limits), Cpu(after.Resources.Limits));
        Value("limits.memory", Memory(before?.Resources.Limits), Memory(after.Resources.Limits));
        Named("description", before?.Description ?? "", after.Description);
        Named(
            "extendedResources",
            Key(before?.ExtendedResources.Select(resource => $"{resource.Name}={resource.Quantity}")),
            Key(after.ExtendedResources.Select(resource => $"{resource.Name}={resource.Quantity}")));
        Named(
            "allowedResourceTypes",
            Key(before?.AllowedResourceTypes.Order()),
            Key(after.AllowedResourceTypes.Order()));
        Named("tenantAccess", TenantAccess(before?.TenantAccess), TenantAccess(after.TenantAccess));
        Named(
            "targetMappings",
            Key(before?.TargetMappings.Select(mapping => mapping.ConfigurationKey)),
            Key(after.TargetMappings.Select(mapping => mapping.ConfigurationKey)));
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

    private static string? Flag(bool? value) => value switch
    {
        null => null,
        true => "true",
        false => "false",
    };

    private static string? Cpu(ComputeProfileResourceQuantity? quantity) =>
        quantity is null ? null : quantity.CpuMillis.ToString(CultureInfo.InvariantCulture) + "m";

    private static string? Memory(ComputeProfileResourceQuantity? quantity) => quantity is null
        ? null
        : quantity.MemoryMi.ToString(CultureInfo.InvariantCulture) + "Mi";

    private static string Key(IEnumerable<string>? items) => items is null ? "" : string.Join('\n', items);

    private static string TenantAccess(ComputeProfileTenantAccess? access) => access switch
    {
        null => "",
        AllTenantsComputeProfileAccess => ComputeProfileTenantAccessKinds.AllTenants,
        SelectedTenantsComputeProfileAccess selected => Key(selected.TenantIds.Order(StringComparer.Ordinal)),
        _ => throw new ArgumentOutOfRangeException(nameof(access)),
    };
}

internal static class ComputeProfileAuditRecords
{
    /// <summary>
    ///     One <see cref="ComputeProfileAudit.Updated" /> record per profile that stopped being the default.
    /// </summary>
    public static async Task AppendDemotionsAsync(
        AppendPlatformAuditRecord append,
        IEnumerable<(ComputeProfile Before, ComputeProfile After)> demoted,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        foreach (var (before, after) in demoted)
            if (ComputeProfileAudit.UpdatedRecord(before, after, actor) is { } record)
                await append(record, session, cancellationToken);
    }
}
