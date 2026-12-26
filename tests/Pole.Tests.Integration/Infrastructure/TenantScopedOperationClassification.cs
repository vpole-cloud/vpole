// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using static Pole.Tests.Integration.Infrastructure.TenantScopedOperationKind;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>Why a tenant operation needs a Tenant-scoped permission instead of a resource-group target.</summary>
public enum TenantScopedOperationKind
{
    /// <summary>Reads or changes an object of the tenant itself, which no resource group contains.</summary>
    TenantObject,

    /// <summary>
    ///     Combines data from every group of the tenant, or administers access across them, so only a tenant-wide role
    ///     may use it.
    /// </summary>
    TenantWideView,
}

/// <summary>
///     The reviewed classification of every production tenant operation whose permission is Tenant-scoped. A new
///     Tenant-scoped operation fails <c>OperationAccessArchitectureTests</c> until it is reviewed and listed here;
///     every other tenant operation declares a resource-group target or belongs to any member, so each tenant-facing
///     read declares its scope. A member of selected groups only holds no Tenant-scoped permission, so these
///     operations reject them.
/// </summary>
public static class TenantScopedOperationClassification
{
    private const string F = "Pole.Features.";

    public static IReadOnlyDictionary<string, TenantScopedOperationKind> Reviewed { get; }
        = new Dictionary<string, TenantScopedOperationKind>(StringComparer.Ordinal)
        {
            // Every record of the tenant.
            [F + "Audit.Application.Endpoints.ListTenantAuditRecordsRequest"] = TenantWideView,
            // Zones belong to the tenant.
            [F + "Domains.Application.Endpoints.CreateDomainZoneRequest"] = TenantObject,
            [F + "Domains.Application.Endpoints.DeleteDomainZoneRequest"] = TenantObject,
            // Bindings of every WebService in the zone; a WebService reads its own hostnames.
            [F + "Domains.Application.Endpoints.GetDomainZoneBindingsRequest"] = TenantWideView,
            [F + "Domains.Application.Endpoints.GetDomainZoneRequest"] = TenantObject,
            [F + "Domains.Application.Endpoints.GetDomainZonesRequest"] = TenantObject,
            // A source and its settings; runs, inventories and previews name resources of every group.
            [F + "GitOps.Application.Endpoints.Sources.CreateRepositorySourceRequest"] = TenantObject,
            [F + "GitOps.Application.Endpoints.Sources.DeleteRepositorySourceRequest"] = TenantObject,
            [F + "GitOps.Application.Endpoints.Sources.GetRepositoryRunRequest"] = TenantWideView,
            [F + "GitOps.Application.Endpoints.Sources.GetRepositorySourceRequest"] = TenantObject,
            [F + "GitOps.Application.Endpoints.Sources.ListAdoptionCandidatesRequest"] = TenantWideView,
            [F + "GitOps.Application.Endpoints.Sources.ListRepositoryOperationsRequest"] = TenantWideView,
            [F + "GitOps.Application.Endpoints.Sources.ListRepositoryResourcesRequest"] = TenantWideView,
            [F + "GitOps.Application.Endpoints.Sources.ListRepositoryRunsRequest"] = TenantWideView,
            [F + "GitOps.Application.Endpoints.Sources.ListRepositorySourcesRequest"] = TenantObject,
            [F + "GitOps.Application.Endpoints.Sources.PauseRepositorySourceRequest"] = TenantObject,
            [F + "GitOps.Application.Endpoints.Sources.Previews.ConfirmLifecyclePreviewRequest"] = TenantWideView,
            [F + "GitOps.Application.Endpoints.Sources.Previews.CreateLifecyclePreviewRequest"] = TenantWideView,
            [F + "GitOps.Application.Endpoints.Sources.Previews.GetLifecyclePreviewRequest"] = TenantWideView,
            [F + "GitOps.Application.Endpoints.Sources.Previews.ListLifecyclePreviewRequest"] = TenantWideView,
            [F + "GitOps.Application.Endpoints.Sources.ResumeRepositorySourceRequest"] = TenantObject,
            [F + "GitOps.Application.Endpoints.Sources.RetryRepositorySourceRequest"] = TenantObject,
            [F + "GitOps.Application.Endpoints.Sources.SyncRepositorySourceRequest"] = TenantObject,
            [F + "GitOps.Application.Endpoints.Sources.UpdateRepositorySourceRequest"] = TenantObject,
            // Provider connections and repositories hold no group data.
            [F + "GitProviders.Application.Endpoints.Connections.AuthorizeGitHubRequest"] = TenantObject,
            [F + "GitProviders.Application.Endpoints.Connections.BeginGitHubInstallationRequest"] = TenantObject,
            [F + "GitProviders.Application.Endpoints.Connections.CompleteGitHubInstallationRequest"] = TenantObject,
            [F + "GitProviders.Application.Endpoints.Connections.ConnectGitHubInstallationRequest"] = TenantObject,
            [F + "GitProviders.Application.Endpoints.Connections.DeleteGitProviderConnectionRequest"] = TenantObject,
            [F + "GitProviders.Application.Endpoints.Connections.GetGitHubSetupInstallationsRequest"] = TenantObject,
            [F + "GitProviders.Application.Endpoints.Connections.GetGitProviderConnectionsRequest"] = TenantObject,
            [F + "GitProviders.Application.Endpoints.Repositories.AnalyzeProviderRepositoryRequest"] = TenantObject,
            [F + "GitProviders.Application.Endpoints.Repositories.GetProviderBranchesRequest"] = TenantObject,
            [F + "GitProviders.Application.Endpoints.Repositories.GetProviderRepositoriesRequest"] = TenantObject,
            [F + "GitProviders.Application.Endpoints.Repositories.LinkProviderRepositoryRequest"] = TenantObject,
            [F + "GitProviders.Application.Endpoints.SourceRepositories.DeleteSourceRepositoryRequest"] = TenantObject,
            [F + "GitProviders.Application.Endpoints.SourceRepositories.GetSourceRepositoriesRequest"] = TenantObject,
            [F + "GitProviders.Application.Endpoints.SourceRepositories.ReanalyzeSourceRepositoryRequest"]
                = TenantObject,
            // Administration of every member's access in every group: grants change who reaches a resource.
            [F + "PrivateAccess.Application.Endpoints.CreatePrivateAccessGrantRequest"] = TenantWideView,
            [F + "PrivateAccess.Application.Endpoints.ManagePrivateAccessGrantsRequest"] = TenantWideView,
            [F + "PrivateAccess.Application.Endpoints.RevokePrivateAccessGrantRequest"] = TenantWideView,
            // Aggregates over every group.
            [F + "Quotas.Application.Endpoints.GetTenantQuotaUsageRequest"] = TenantWideView,
            // Ends every role assigned in the group, which members of the group may not decide.
            [F + "ResourceGroups.Application.Endpoints.DeleteResourceGroupRequest"] = TenantWideView,
        };

    /// <summary>
    ///     The reviewed operations any membership may use, also one of selected resource groups only. Each answers
    ///     from platform data that names no tenant resource, or only from the caller's own subject or read scope.
    /// </summary>
    public static IReadOnlySet<string> AnyMember { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        // Platform catalogs that placing a resource in any group needs.
        F + "ComputeProfiles.Application.Endpoints.GetAvailableComputeProfilesRequest",
        F + "DeploymentTargets.Application.Endpoints.GetAvailableDeploymentTargetsRequest",
        F + "DeploymentTargets.Application.Endpoints.GetClusterRequest",
        F + "StorageProfiles.Application.Endpoints.GetAvailableStorageProfilesRequest",
        // The caller's own Private Access grants, which do not depend on a role in the resource's group.
        F + "PrivateAccess.Application.Endpoints.CreatePrivateAccessSessionRequest",
        F + "PrivateAccess.Application.Endpoints.GetPrivateAccessGrantRequest",
        F + "PrivateAccess.Application.Endpoints.ListPrivateAccessGrantsRequest",
        F + "PrivateAccess.Application.Endpoints.ListPrivateAccessResourceGrantsRequest",
        // Results are filtered by each type's resource-group read scope.
        F + "Search.Application.Common.GetSearchRequest",
    };
}
