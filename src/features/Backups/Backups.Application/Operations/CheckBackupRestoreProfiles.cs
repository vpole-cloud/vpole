// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Backups.Application.Providers;
using Pole.Features.Backups.Domain;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Workloads;

namespace Pole.Features.Backups.Application.Operations;

/// <summary>The profiles chosen for a restore. A null ID keeps the profile that the archive describes.</summary>
public sealed record BackupRestoreProfileChoice(
    string? ComputeProfileId,
    string? StorageProfileId
);

/// <summary>The profiles that the restored resource gets.</summary>
public sealed record BackupRestoreProfiles(
    ResolvedComputeProfile Compute,
    ResolvedStorageProfile Storage
);

/// <summary>
///     A new resource can no longer select these original profiles of the archive, so the request must choose others.
/// </summary>
public sealed record BackupRestoreProfileChoiceRequired(
    bool Compute,
    bool Storage
);

public sealed record BackupRestoreComputeRuntimeClassUnsupported(
    string ComputeProfileId
);

public union CheckBackupRestoreProfilesOutcome(
    BackupRestoreProfiles,
    BackupRestoreProfileChoiceRequired,
    BackupRestoreComputeRuntimeClassUnsupported,
    ComputeProfileResolutionError,
    StorageProfileResolutionError);

/// <summary>
///     Checks at request time that the restored resource may select its profiles on the archive's deployment target.
///     Creating the resource repeats the check and locks the profiles.
/// </summary>
public sealed class CheckBackupRestoreProfiles(
    BackupProviderCatalog providers,
    ResolveComputeProfile resolveCompute,
    ResolveStorageProfile resolveStorage
)
{
    public async Task<CheckBackupRestoreProfilesOutcome> ExecuteAsync(
        BackupArchive archive,
        BackupRestoreProfileChoice choice,
        int? storageGiB,
        CancellationToken ct)
    {
        var type = ResourceTypeId.Create(archive.ResourceType);
        var target = archive.Placement.DeploymentTargetId;
        var compute = await resolveCompute(
            new(choice.ComputeProfileId ?? archive.Placement.ComputeProfile.Id, target, archive.TenantId, type),
            ct);
        var storage = await resolveStorage(
            new(
                choice.StorageProfileId ?? archive.Placement.StorageProfile.Id,
                target,
                archive.TenantId,
                type,
                storageGiB ?? archive.StorageGiB),
            ct);

        var required = new BackupRestoreProfileChoiceRequired(
            choice.ComputeProfileId is null && compute is ComputeProfileResolutionError,
            choice.StorageProfileId is null && storage is StorageProfileResolutionError unavailable &&
            NeedsAnotherProfile(unavailable));
        if (required.Compute || required.Storage)
            return required;

        return (compute, storage) switch
        {
            (ComputeProfileResolutionError error, _) => error,
            (_, StorageProfileResolutionError error) => error,
            (ResolvedComputeProfile { RuntimeClassName: { Length: > 0 } } profile, _) when providers
                    .Find(archive.ResourceType)
                    ?.SupportsComputeRuntimeClass !=
                true => new BackupRestoreComputeRuntimeClassUnsupported(profile.ComputeProfileId),
            (ResolvedComputeProfile profile, ResolvedStorageProfile storageProfile) => new BackupRestoreProfiles(
                profile,
                storageProfile),
        };
    }

    // Another size, or a later attempt when the cluster does not answer, can still use the original profile.
    private static bool NeedsAnotherProfile(StorageProfileResolutionError error) => error switch
    {
        StorageProfileNotFound or StorageProfileDisabled or StorageProfileTenantAccessDenied
            or StorageProfileResourceTypeNotAllowed or StorageProfileDeploymentTargetNotConfigured
            or StorageProfileStorageClassUnavailable => true,
        StorageProfileSizeNotAllowed or StorageProfileDiscoveryUnavailable => false,
    };
}
