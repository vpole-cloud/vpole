// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Backups.Contracts;

public sealed record BackupSourceUnavailable;

public sealed record BackupSourceUnsupported;

public union DescribeBackupSourceOutcome(
    BackupServiceSnapshot,
    BackupSourceUnavailable,
    BackupSourceUnsupported);

public sealed record BackupScheduleAccepted;

public sealed record BackupRetentionInvalid;

public union ValidateBackupScheduleOutcome(BackupScheduleAccepted, BackupRetentionInvalid);

public sealed record BackupRestoreNameAccepted;

/// <param name="Rule">What the provider accepts, as a sentence for the user.</param>
public sealed record BackupRestoreNameInvalid(
    string Rule
);

public union ValidateBackupRestoreNameOutcome(BackupRestoreNameAccepted, BackupRestoreNameInvalid);
