// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Tests.Integration.Audit;

/// <summary>
///     Mutating endpoints whose features are not yet audited (#147, #157). Remove an entry when
///     its endpoint declares audit actions or an exemption; the coverage check fails on stale entries.
///     Parent epic: #3. The list must be empty when the epic is complete.
/// </summary>
internal static class AuditEndpointAllowlist
{
    public static IReadOnlySet<string> Entries { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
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
