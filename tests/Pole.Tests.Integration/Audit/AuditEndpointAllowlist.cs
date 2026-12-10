// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Tests.Integration.Audit;

/// <summary>
///     Mutating endpoints whose features are not yet audited (#145, #146, #147). Remove an entry when
///     its endpoint declares audit actions or an exemption; the coverage check fails on stale entries.
///     Parent epic: #3. The list must be empty when the epic is complete.
/// </summary>
internal static class AuditEndpointAllowlist
{
    public static IReadOnlySet<string> Entries { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        // #145 Resource groups, domains, connections, secrets and backups
        "Backups.CreateBackupDestination",
        "Backups.CreateBackupPolicy",
        "Backups.DeleteBackupDestination",
        "Backups.DeleteBackupPolicy",
        "Backups.ForgetBackupArchive",
        "Backups.RestoreBackup",
        "Backups.RunBackup",
        "Backups.UpdateBackupDestination",
        "Backups.UpdateBackupPolicy",
        "BindSecret",
        "CreateDomainZone",
        "CreateIsolationScope",
        "CreateResourceConnection",
        "CreateResourceGroup",
        "CreateSecret",
        "DeleteDomainZone",
        "DeleteIsolationScope",
        "DeleteResourceConnection",
        "DeleteResourceGroup",
        "DeleteSecret",
        "DetachSecretBinding",
        "RetryResourceDeployment",
        "RetryRuntimeCell",
        "RotateSecret",
        "UpdateResourceGroup",
        // #146 Membership, GitOps, source delivery and Private Access
        "AcceptTenantInvitation",
        "AnalyzeProviderRepository",
        "BeginGitHubInstallation",
        "ConfirmGitLifecyclePreview",
        "CreateGitLifecyclePreview",
        "CreateGitRepositorySource",
        "CreatePrivateAccessGrant",
        "CreatePrivateAccessSession",
        "CreateSourceBuildConfiguration",
        "CreateTenantInvitation",
        "DELETE /api/v1/realtime/session",
        "DeleteGitProviderConnection",
        "DeleteGitRepositorySource",
        "DeleteSourceBuildConfiguration",
        "DeleteSourceRepository",
        "DeleteTenantMember",
        "LinkProviderRepository",
        "POST /api/v1/realtime/session",
        "PauseGitRepositorySource",
        "PreviewTenantInvitation",
        "ReanalyzeSourceRepository",
        "ReceiveGitHubWebhook",
        "ResendTenantInvitation",
        "ResumeGitRepositorySource",
        "RetryGitRepositorySource",
        "RevokePrivateAccessGrant",
        "RevokeTenantInvitation",
        "StartInvitationOnboarding",
        "StartManualSourceBuild",
        "SyncGitRepositorySource",
        "UpdateGitRepositorySource",
        "UpdateSourceBuildConfiguration",
        "UpdateTenantInvitation",
        "UpdateTenantMember",
        // #147 Platform operations
        "CreateComputeProfile",
        "CreateDeploymentTarget",
        "CreateStorageProfile",
        "CreateTenant",
        "CreateUser",
        "DeleteComputeProfile",
        "DeleteDeploymentTarget",
        "RewrapDeploymentTargetCredentials",
        "RewrapRegistryCredentials",
        "RotateDeploymentTargetCredentials",
        "UpdateComputeProfile",
        "UpdateDeploymentTarget",
        "UpdateDeploymentTargetNetworkPolicy",
        "UpdateStorageProfile",
        "UpsertTenantQuotaPolicy",
        "ValidateDeploymentTarget",
        // SeaweedFS (#157)
        "CreateSeaweedFSBucket",
        "CreateSeaweedFSService",
        "DeleteSeaweedFSBucket",
        "DeleteSeaweedFSService",
        "RestoreSeaweedFSBucket",
        "RestoreSeaweedFSService",
        "RotateSeaweedFSBucketCredentials",
        "UpdateSeaweedFSService",
    };
}
