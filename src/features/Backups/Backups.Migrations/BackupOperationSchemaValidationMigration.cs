// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;
using static Pole.Features.Backups.Migrations.BackupCollectionSchema;

namespace Pole.Features.Backups.Migrations;

public sealed class BackupOperationSchemaValidationMigration : IMigration
{
    public ObjectId Id => new("6af5a10031800609592fefa4");
    public string Name => "Backup operation document validation";
    public string Description => "Require variant-specific execution, successful identities and precise PITR targets.";

    public Task Up(IMongoDatabase context, CancellationToken cancellationToken = default) => ApplyAsync(
        context,
        "BackupOperations",
        Object(
            ("_id", Text()),
            ("TenantId", Text()),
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
                            Object(("_id", Text()), ("Name", Text()), ("StorageGiB", Nullable(Number("int", 1))))),
                        ("Execution", RestoreExecution())))),
            ("Origin", Origin()),
            ("CreatedAt", Type("date")),
            ("UpdatedAt", Type("date")),
            ("LastAttemptFailure", Nullable(Text()))),
        cancellationToken);
}
