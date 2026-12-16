// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;
using static Pole.Features.Backups.Migrations.BackupCollectionSchema;

namespace Pole.Features.Backups.Migrations;

/// <summary>
///     Policies and operations store the resource group that authorizes them, copied from the source and archive when
///     they are created. Pole has no deployed data, so no document needs a backfill.
/// </summary>
public sealed class BackupResourceGroupSchemaValidationMigration : IMigration
{
    public ObjectId Id => new("6b760139b213917a38c38001");
    public string Name => "Backup policy and operation resource groups";

    public string Description =>
        "Require the immutable resource group on backup policies and operations, which scopes their reads and actions.";

    public async Task Up(IMongoDatabase context, CancellationToken cancellationToken = default)
    {
        await ApplyAsync(
            context,
            "BackupPolicies",
            Object(
                ("_id", Text()),
                ("TenantId", Text()),
                ("ResourceGroupId", Text()),
                ("Name", Text()),
                ("ResourceType", Text()),
                ("ResourceId", Text()),
                ("DestinationId", Text()),
                ("ArchiveId", Text()),
                ("Schedule", Text()),
                ("Suspended", Type("bool")),
                ("RetentionDays", Number("int", 1)),
                ("Revision", Number("long", 1)),
                ("AppliedRevision", Number("long", 0)),
                ("FailureCode", Nullable(Text())),
                ("Lifecycle",
                    OneOf(
                        Variant("BackupPolicyLifecycle", "ActiveBackupPolicy"),
                        Variant("BackupPolicyLifecycle", "StoppingBackupPolicy"))),
                ("Dispatch", Dispatch()),
                ("PlanningFence", Number("long", 0)),
                ("Observation",
                    Nullable(
                        Object(
                            ("WalArchivingStatus", Text()),
                            ("WalStatusChangedAt", Nullable(Type("date"))),
                            ("LastSuccessfulBackupAt", Nullable(Type("date"))),
                            ("NextScheduledAt", Nullable(Type("date"))),
                            ("NativeScheduleEnabled", Type("bool"))))),
                ("Application",
                    OneOf(
                        Variant("BackupPolicyApplication", "ApplyingBackupPolicy"),
                        Variant(
                            "BackupPolicyApplication",
                            "DrainingBackupPolicy",
                            ("ArchiveId", Text()),
                            ("Suspension", Suspension()))))),
            cancellationToken);
        await ApplyAsync(
            context,
            "BackupOperations",
            Object(
                ("_id", Text()),
                ("TenantId", Text()),
                ("ResourceGroupId", Text()),
                ("IdempotencyKey", Text()),
                ("PolicyId", Text()),
                ("ArchiveId", Text()),
                ("Work",
                    OneOf(
                        Variant("BackupOperationWork", "ManualBackupWork", ("Execution", CopyExecution())),
                        Variant(
                            "BackupOperationWork",
                            "ScheduledBackupWork",
                            ("NativeUid", Text()),
                            ("ObservedPolicyRevision", Number("long", 1)),
                            ("ScanId", Text()),
                            ("Execution", ScheduledExecution())),
                        Variant(
                            "BackupOperationWork",
                            "RestoreBackupWork",
                            ("Selection", Selection()),
                            ("Resource",
                                Object(
                                    ("_id", Text()),
                                    ("Name", Text()),
                                    ("StorageGiB", Nullable(Number("int", 1))))),
                            ("Execution", RestoreExecution())))),
                ("Origin", Origin()),
                ("CreatedAt", Type("date")),
                ("UpdatedAt", Type("date")),
                ("LastAttemptFailure", Nullable(Text()))),
            cancellationToken);
    }
}
