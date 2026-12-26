// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.Audit.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Auditing;

/// <summary>
///     Audit actions of tenant secrets. Values, key mappings and key names are never stored: key names and
///     mappings are recorded by field name only, and the stored version number is the only value. Binding
///     actions name the consuming resource after the secret, so they appear on both timelines.
/// </summary>
internal static class SecretAudit
{
    public const string Namespace = "pole/secret";
    public const string Created = Namespace + ".created";
    public const string Updated = Namespace + ".updated";
    public const string Rotated = Namespace + ".rotated";
    public const string Deleted = Namespace + ".deleted";
    public const string Bound = Namespace + ".bound";
    public const string BindingUpdated = Namespace + ".binding-updated";
    public const string Detached = Namespace + ".detached";

    /// <summary>The stored value version; 0 means a declared secret whose values are not supplied yet.</summary>
    public const string VersionField = "version";

    public const string PurposeField = "purpose";
    public const string KeyNamesField = "keyNames";
    public const string KeyMappingsField = "keyMappings";

    public static TenantAuditActions Actions { get; } = new(
        Namespace,
        [
            new TenantAuditAction(Created, AuditVisibility.ResourceReaders, [VersionField]),
            new TenantAuditAction(Updated, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(Rotated, AuditVisibility.ResourceReaders, [VersionField]),
            new TenantAuditAction(Deleted, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(Bound, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(BindingUpdated, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(Detached, AuditVisibility.ResourceReaders, []),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AuditActor GitOps(string sourceId, string runId) => AuditSourceTypes.GitOpsRun(sourceId, runId);

    public static AppendTenantAuditRecordRequest CreatedRecord(Secret secret, AuditActor actor) => Record(
        secret,
        Created,
        actor,
        [AuditChange.WithValues(VersionField, null, Version(secret.CurrentVersion))]);

    /// <summary>
    ///     A declared metadata change; <see langword="null" /> when neither purpose nor key names changed.
    /// </summary>
    public static AppendTenantAuditRecordRequest? UpdatedRecord(
        Secret before,
        Secret after,
        AuditActor actor)
    {
        var changes = new List<AuditChange>();
        if (before.Purpose != after.Purpose)
            changes.Add(AuditChange.Named(PurposeField));
        if (!SameKeys(before, after))
            changes.Add(AuditChange.Named(KeyNamesField));
        return changes.Count == 0 ? null : Record(after, Updated, actor, changes);
    }

    public static AppendTenantAuditRecordRequest RotatedRecord(
        Secret before,
        Secret after,
        AuditActor actor) => Record(
        after,
        Rotated,
        actor,
        [
            AuditChange.WithValues(VersionField, Version(before.CurrentVersion), Version(after.CurrentVersion)),
            .. SameKeys(before, after) ? [] : new[] { AuditChange.Named(KeyNamesField) },
        ]);

    public static AppendTenantAuditRecordRequest DeletedRecord(Secret secret, AuditActor actor) =>
        Record(secret, Deleted, actor, []);

    /// <summary>A GitOps change to the key mappings of an existing binding, recorded by field name.</summary>
    public static AppendTenantAuditRecordRequest BindingUpdatedRecord(
        Secret secret,
        SecretBinding binding,
        AuditActor actor,
        RegisteredResource? consumer) => BindingRecord(
        secret,
        binding,
        BindingUpdated,
        actor,
        consumer,
        [AuditChange.Named(KeyMappingsField)]);

    /// <summary>
    ///     A binding action for <paramref name="binding" />. A consumer that is no longer registered is named by
    ///     its ID in the secret's group.
    /// </summary>
    public static AppendTenantAuditRecordRequest BindingRecord(
        Secret secret,
        SecretBinding binding,
        string actionId,
        AuditActor actor,
        RegisteredResource? consumer,
        IReadOnlyList<AuditChange>? changes = null) => new(
        secret.TenantId,
        actionId,
        actor,
        [
            Subject(secret),
            new AuditSubject(
                binding.Consumer.ResourceType,
                binding.Consumer.ResourceId,
                consumer?.DisplayName ?? binding.Consumer.ResourceId,
                consumer?.ResourceGroupId ?? secret.ResourceGroupId),
        ],
        changes ?? []);

    private static AppendTenantAuditRecordRequest Record(
        Secret secret,
        string actionId,
        AuditActor actor,
        IReadOnlyList<AuditChange> changes) => new(secret.TenantId, actionId, actor, [Subject(secret)], changes);

    // Key names are a set: an order-only difference is not a change.
    private static bool SameKeys(Secret before, Secret after) =>
        before.KeyNames.ToHashSet(StringComparer.Ordinal).SetEquals(after.KeyNames);

    private static AuditSubject Subject(Secret secret) =>
        new(Namespace, secret.Id, secret.Name, secret.ResourceGroupId);

    private static string Version(long version) => version.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
