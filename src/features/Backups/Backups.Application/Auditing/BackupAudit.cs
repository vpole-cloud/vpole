// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Pole.ASP.Helpers;
using Pole.Features.Backups.Application.Operations;
using Pole.Features.Backups.Domain;

namespace Pole.Features.Backups.Application.Auditing;

/// <summary>
///     Audit actions of backup destinations and policies. A policy, its source and its destination share one
///     resource group, so every subject carries that group. Policy actions name the source resource, which
///     puts them on its timeline; a restore also names the new target resource. Credential references are
///     recorded by field name only.
/// </summary>
internal static class BackupAudit
{
    public const string DestinationNamespace = "pole/backup-destination";
    public const string DestinationCreated = DestinationNamespace + ".created";
    public const string DestinationDeleted = DestinationNamespace + ".deleted";

    public const string PolicyNamespace = "pole/backup-policy";
    public const string PolicyCreated = PolicyNamespace + ".created";
    public const string PolicyUpdated = PolicyNamespace + ".updated";
    public const string PolicyDeletionRequested = PolicyNamespace + ".deletion-requested";
    public const string BackupRequested = PolicyNamespace + ".backup-requested";
    public const string RestoreRequested = PolicyNamespace + ".restore-requested";
    public const string ArchiveForgotten = PolicyNamespace + ".archive-forgotten";

    public const string EndpointField = "endpoint";
    public const string BucketField = "bucket";
    public const string PrefixField = "prefix";
    public const string CredentialsField = "credentials";

    public const string ScheduleField = "schedule";
    public const string SuspendedField = "suspended";
    public const string RetentionDaysField = "retentionDays";

    /// <summary>A policy's destination, recorded by its name.</summary>
    public const string DestinationField = "destination";

    public const string TargetNameField = "targetName";
    public const string StorageGiBField = "storageGiB";
    public const string ComputeProfileField = "computeProfile";
    public const string StorageProfileField = "storageProfile";
    public const string BackupIdField = "backupId";
    public const string TargetTimeField = "targetTime";

    private static readonly string[] PolicyValueFields =
        [ScheduleField, SuspendedField, RetentionDaysField, DestinationField];

    public static TenantAuditActions DestinationActions { get; } = new(
        DestinationNamespace,
        [
            new TenantAuditAction(
                DestinationCreated,
                AuditVisibility.ResourceReaders,
                [EndpointField, BucketField, PrefixField]),
            new TenantAuditAction(DestinationDeleted, AuditVisibility.ResourceReaders, []),
        ]);

    public static TenantAuditActions PolicyActions { get; } = new(
        PolicyNamespace,
        [
            new TenantAuditAction(PolicyCreated, AuditVisibility.ResourceReaders, PolicyValueFields),
            new TenantAuditAction(PolicyUpdated, AuditVisibility.ResourceReaders, PolicyValueFields),
            new TenantAuditAction(PolicyDeletionRequested, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(BackupRequested, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(
                RestoreRequested,
                AuditVisibility.ResourceReaders,
                [
                    TargetNameField,
                    StorageGiBField,
                    ComputeProfileField,
                    StorageProfileField,
                    BackupIdField,
                    TargetTimeField,
                ]),
            new TenantAuditAction(ArchiveForgotten, AuditVisibility.ResourceReaders, []),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AuditActor GitOps(string sourceId, string runId) => AuditSourceTypes.GitOpsRun(sourceId, runId);

    public static AppendTenantAuditRecordRequest DestinationCreatedRecord(
        BackupDestination destination,
        AuditActor actor) => new(
        destination.TenantId,
        DestinationCreated,
        actor,
        [Subject(destination)],
        [
            AuditChange.WithValues(EndpointField, null, destination.Storage.Endpoint),
            AuditChange.WithValues(BucketField, null, destination.Storage.Bucket),
            .. destination.Storage.Prefix.Length == 0
                ? []
                : new[] { AuditChange.WithValues(PrefixField, null, destination.Storage.Prefix) },
            AuditChange.Named(CredentialsField),
        ]);

    public static AppendTenantAuditRecordRequest DestinationDeletedRecord(
        BackupDestination destination,
        AuditActor actor) => new(destination.TenantId, DestinationDeleted, actor, [Subject(destination)], []);

    public static AppendTenantAuditRecordRequest PolicyCreatedRecord(
        BackupPolicy policy,
        BackupArchive archive,
        BackupDestination destination,
        AuditActor actor) => new(
        policy.TenantId,
        PolicyCreated,
        actor,
        [Subject(policy, archive), Source(archive), Subject(destination)],
        [
            AuditChange.WithValues(ScheduleField, null, policy.Schedule),
            AuditChange.WithValues(SuspendedField, null, Text(policy.Suspended)),
            AuditChange.WithValues(RetentionDaysField, null, Text(policy.RetentionDays)),
            AuditChange.WithValues(DestinationField, null, destination.Name),
        ]);

    /// <summary>The changed schedule settings and destination; <see langword="null" /> when none changed.</summary>
    public static AppendTenantAuditRecordRequest? PolicyUpdatedRecord(
        BackupPolicy before,
        BackupPolicy after,
        BackupArchive archive,
        BackupDestination previousDestination,
        BackupDestination destination,
        AuditActor actor)
    {
        var changes = new List<AuditChange>();
        if (before.Schedule != after.Schedule)
            changes.Add(AuditChange.WithValues(ScheduleField, before.Schedule, after.Schedule));
        if (before.Suspended != after.Suspended)
            changes.Add(AuditChange.WithValues(SuspendedField, Text(before.Suspended), Text(after.Suspended)));
        if (before.RetentionDays != after.RetentionDays)
            changes.Add(
                AuditChange.WithValues(RetentionDaysField, Text(before.RetentionDays), Text(after.RetentionDays)));
        if (before.DestinationId != after.DestinationId)
            changes.Add(AuditChange.WithValues(DestinationField, previousDestination.Name, destination.Name));
        return changes.Count == 0
            ? null
            : new(
                after.TenantId,
                PolicyUpdated,
                actor,
                [Subject(after, archive), Source(archive), Subject(destination)],
                changes);
    }

    public static AppendTenantAuditRecordRequest PolicyDeletionRequestedRecord(
        BackupPolicy policy,
        BackupArchive archive,
        BackupDestination destination,
        AuditActor actor) => new(
        policy.TenantId,
        PolicyDeletionRequested,
        actor,
        [Subject(policy, archive), Source(archive), Subject(destination)],
        []);

    public static AppendTenantAuditRecordRequest BackupRequestedRecord(
        BackupPolicy policy,
        BackupArchive archive,
        AuditActor actor) => new(
        policy.TenantId,
        BackupRequested,
        actor,
        [Source(archive), Subject(policy, archive)],
        []);

    /// <summary>
    ///     A restore into a new resource of the source's type and group, with the profiles it gets by name. A policy
    ///     that no longer exists is named by its ID.
    /// </summary>
    public static AppendTenantAuditRecordRequest RestoreRequestedRecord(
        BackupArchive archive,
        BackupRestoreSelection selection,
        BackupRestoreResource target,
        BackupRestoreProfiles profiles,
        BackupPolicy? policy,
        AuditActor actor) => new(
        archive.TenantId,
        RestoreRequested,
        actor,
        [
            Source(archive),
            new AuditSubject(archive.ResourceType, target.Id, target.Name, archive.Placement.ResourceGroupId),
            new AuditSubject(
                PolicyNamespace,
                archive.PolicyId,
                policy?.Name ?? archive.PolicyId,
                archive.Placement.ResourceGroupId),
        ],
        [
            AuditChange.WithValues(TargetNameField, null, target.Name),
            .. target.StorageGiB is { } storage
                ? new[] { AuditChange.WithValues(StorageGiBField, null, Text(storage)) }
                : [],
            AuditChange.WithValues(ComputeProfileField, null, profiles.Compute.DisplayName),
            AuditChange.WithValues(StorageProfileField, null, profiles.Storage.DisplayName),
            selection switch
            {
                BackupCopySelection copy => AuditChange.WithValues(BackupIdField, null, copy.BackupId),
                BackupTimeSelection time => AuditChange.WithValues(
                    TargetTimeField,
                    null,
                    time.TargetTimeUtc.ToString("O", CultureInfo.InvariantCulture)),
            },
        ]);

    public static AppendTenantAuditRecordRequest ArchiveForgottenRecord(
        BackupArchive archive,
        BackupDestination destination,
        AuditActor actor) => new(
        archive.TenantId,
        ArchiveForgotten,
        actor,
        [Source(archive), Subject(destination)],
        []);

    private static AuditSubject Subject(BackupDestination destination) => new(
        DestinationNamespace,
        destination.Id,
        destination.Name,
        destination.ResourceGroupId);

    private static AuditSubject Subject(BackupPolicy policy, BackupArchive archive) => new(
        PolicyNamespace,
        policy.Id,
        policy.Name,
        archive.Placement.ResourceGroupId);

    private static AuditSubject Source(BackupArchive archive) => new(
        archive.ResourceType,
        archive.ResourceId,
        archive.ResourceName,
        archive.Placement.ResourceGroupId);

    private static string Text(bool value) => value ? "true" : "false";

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}
