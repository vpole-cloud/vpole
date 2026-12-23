// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Backups.Domain;
using Pole.Features.GitOps.Contracts;

namespace Pole.Features.Backups.Application.Configuration;

public sealed record BackupDestinationInput(
    string Name,
    string ResourceGroupId,
    string IsolationScopeId,
    string Endpoint,
    string Bucket,
    string Prefix,
    string CredentialSecretId,
    string AccessKeyIdKey,
    string SecretAccessKeyKey
)
{
    public BackupStorage Storage() => new(
        Endpoint,
        Bucket,
        Prefix.Trim('/'),
        CredentialSecretId,
        AccessKeyIdKey,
        SecretAccessKeyKey);
}

public sealed record BackupPolicyInput(
    string Name,
    string ResourceType,
    string ResourceId,
    string DestinationId,
    string Schedule,
    bool Suspended,
    int RetentionDays
);

public sealed record BackupConfigurationWrite<T>(
    string TenantId,
    string Id,
    long ExpectedRevision,
    T Input
);

public sealed record BackupDestinationDto(
    string Id,
    string Name,
    string ResourceGroupId,
    string IsolationScopeId,
    string Endpoint,
    string Bucket,
    string Prefix,
    string CredentialSecretId,
    string AccessKeyIdKey,
    string SecretAccessKeyKey,
    long Revision,
    GitResourceStatus? GitOps = null
)
{
    public static BackupDestinationDto From(BackupDestination d) => new(
        d.Id,
        d.Name,
        d.ResourceGroupId,
        d.IsolationScopeId,
        d.Storage.Endpoint,
        d.Storage.Bucket,
        d.Storage.Prefix,
        d.Storage.CredentialSecretId,
        d.Storage.AccessKeyIdKey,
        d.Storage.SecretAccessKeyKey,
        d.Revision);
}

public sealed record BackupPolicyDto(
    string Id,
    string Name,
    string ResourceGroupId,
    string ResourceType,
    string ResourceId,
    string DestinationId,
    string Schedule,
    bool Suspended,
    int RetentionDays,
    long Revision,
    long AppliedRevision,
    string ArchiveId,
    string? FailureCode,
    bool Deleting,
    DateTime? NextScheduledAt,
    DateTime? LastSuccessfulBackupAt,
    string? WalArchivingStatus,
    GitResourceStatus? GitOps = null
);

public sealed record ArchiveComputeProfileDto(
    string Id,
    string Name,
    long CpuMillis,
    long MemoryMi
);

public sealed record ArchiveStorageProfileDto(
    string Id,
    string Name,
    string MediaType,
    string PerformanceTier
);

/// <summary>
///     A restore stays on <see cref="DeploymentTargetId" />. The profiles describe the source when the archive was
///     created, so either of them can be deleted or unavailable now.
/// </summary>
public sealed record BackupArchiveDto(
    string Id,
    string ResourceGroupId,
    string ResourceType,
    string ResourceId,
    string ResourceName,
    string DestinationId,
    string ServerName,
    bool Active,
    DateTime CreatedAt,
    bool SupportsPointInTimeRecovery,
    int StorageGiB,
    string DeploymentTargetId,
    ArchiveComputeProfileDto ComputeProfile,
    ArchiveStorageProfileDto StorageProfile
);

public sealed record BackupOperationDto(
    string Id,
    string ResourceGroupId,
    string PolicyId,
    string ArchiveId,
    string Kind,
    string State,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string? FailureCode,
    string? NewResourceId,
    string? BackupId,
    DateTime? TargetTime
);

public static class BackupViews
{
    public static BackupPolicyDto From(BackupPolicy p, BackupPolicyScheduleReport report) => new(
        p.Id,
        p.Name,
        p.ResourceGroupId,
        p.ResourceType,
        p.ResourceId,
        p.DestinationId,
        p.Schedule,
        p.Suspended,
        p.RetentionDays,
        p.Revision,
        p.AppliedRevision,
        p.ArchiveId,
        p.FailureCode,
        p.Deleting,
        report.NextScheduledAt,
        report.LastSuccessfulBackupAt,
        report.WalArchivingStatus);

    public static BackupArchiveDto From(BackupArchive a, bool pitr) => new(
        a.Id,
        a.Placement.ResourceGroupId,
        a.ResourceType,
        a.ResourceId,
        a.ResourceName,
        a.DestinationId,
        a.ServerName,
        a.Active,
        a.CreatedAt,
        pitr,
        a.StorageGiB,
        a.Placement.DeploymentTargetId,
        new(
            a.Placement.ComputeProfile.Id,
            a.Placement.ComputeProfile.Name,
            a.Placement.ComputeProfile.CpuMillis,
            a.Placement.ComputeProfile.MemoryMi),
        new(
            a.Placement.StorageProfile.Id,
            a.Placement.StorageProfile.Name,
            a.Placement.StorageProfile.MediaType,
            a.Placement.StorageProfile.PerformanceTier));

    public static BackupOperationDto From(BackupOperation o) => new(
        o.Id,
        o.ResourceGroupId,
        o.PolicyId,
        o.ArchiveId,
        o.Kind.ToString(),
        o.State.ToString(),
        o.CreatedAt,
        o.UpdatedAt,
        o.FailureCode,
        o.Work is RestoreBackupWork restore ? restore.Resource.Id : null,
        BackupId(o.Work),
        o.Work is RestoreBackupWork { Selection: BackupTimeSelection time } ? time.TargetTimeUtc : null);

    internal static string? BackupId(BackupOperationWork work) => work switch
    {
        ManualBackupWork { Execution: CompletedBackupCopy completed } => completed.BackupId,
        ScheduledBackupWork { Execution: CompletedScheduledBackup completed } => completed.BackupId,
        RestoreBackupWork { Selection: BackupCopySelection copy } => copy.BackupId,
        ManualBackupWork { Execution: RequestedBackupCopy or RunningBackupCopy or FailedBackupCopy } => null,
        ScheduledBackupWork
        {
            Execution: RunningScheduledBackup or FailedScheduledBackup or InterruptedScheduledBackup
        } => null,
        RestoreBackupWork { Selection: BackupTimeSelection } => null,
    };
}
