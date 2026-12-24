// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.StorageProfiles.Domain;

namespace Pole.Features.StorageProfiles.Application.Catalog;

internal static class StorageProfileTargetReferences
{
    /// <summary>
    ///     Moves the references of a profile from the targets it mapped to the targets it maps now, in the
    ///     transaction that changes the profile. A kept mapping is not checked again.
    /// </summary>
    public static Task<ApplyDeploymentTargetReferenceChangesOutcome> ChangeAsync(
        ApplyDeploymentTargetReferenceChanges applyChanges,
        string storageProfileId,
        IReadOnlyCollection<StorageProfileTargetMapping> before,
        IReadOnlyCollection<StorageProfileTargetMapping> after,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => applyChanges(
        new ApplyDeploymentTargetReferenceChangesRequest(
            new DeploymentTargetReferenceOwner(DeploymentTargetReferenceOwnerTypes.StorageProfile, storageProfileId),
            AddedDeploymentTargetIds: TargetIds(after).Except(TargetIds(before), StringComparer.Ordinal).ToArray(),
            RemovedDeploymentTargetIds: TargetIds(before).Except(TargetIds(after), StringComparer.Ordinal).ToArray()),
        session,
        cancellationToken);

    private static IEnumerable<string> TargetIds(IEnumerable<StorageProfileTargetMapping> mappings) =>
        mappings.Select(mapping => mapping.DeploymentTargetId);
}
