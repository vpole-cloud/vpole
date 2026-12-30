// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Backups.Contracts;

public sealed record BackupCatalogEntry(
    string BackupId,
    DateTimeOffset CompletedAt
);

public sealed record BackupCatalogCredentials(
    string AccessKeyId,
    string SecretAccessKey
)
{
    public override string ToString() => "BackupCatalogCredentials([REDACTED])";
}

/// <param name="DeploymentTargetId">Its settings say which private addresses the control plane may connect to.</param>
/// <param name="Archive">Where the copies are.</param>
/// <param name="Credentials">Access to the bucket.</param>
public sealed record ListBackupCatalogRequest(
    string DeploymentTargetId,
    BackupArchiveLocation Archive,
    BackupCatalogCredentials Credentials
);

public sealed record BackupCatalogContents(
    IReadOnlyList<BackupCatalogEntry> Entries
);

public sealed record BackupCatalogAccessDenied;

public sealed record BackupCatalogUnavailable;

public sealed record BackupCatalogUnreadable;

public sealed record BackupCatalogTimeout;

public union ReadBackupCatalogOutcome(
    BackupCatalogContents,
    BackupCatalogAccessDenied,
    BackupCatalogUnavailable,
    BackupCatalogUnreadable,
    BackupCatalogTimeout);
