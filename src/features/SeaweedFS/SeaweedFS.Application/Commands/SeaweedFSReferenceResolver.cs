// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.StorageProfiles.Contracts;

namespace Pole.Features.SeaweedFS.Application.Commands;

internal sealed record NamedSeaweedFSReferences(
    string TenantId,
    string ResourceGroupId,
    SeaweedFSPlacementSpec Placement,
    SeaweedFSStorageSpec Storage
);

internal sealed record SelectedSeaweedFSReferences(
    string ResourceGroupId,
    string? IsolationScopeId,
    DeploymentTargetLookupDto Target,
    ResolvedComputeProfile Compute,
    ResolvedStorageProfile Storage,
    int StorageSizeGb
);

/// <summary>What a command says about the fixed fields of an instance. Null means that it says nothing.</summary>
internal sealed record GivenSeaweedFSFixedFields(
    SeaweedFSMode? Mode,
    SeaweedFSStorageSpec? Storage,
    string? ComputeProfile
);

internal union ResolveSeaweedFSReferencesOutcome(SelectedSeaweedFSReferences, SeaweedFSCommandError);

/// <summary>Turns the names of a user, or the IDs that Git accepted, into what a new instance is built from.</summary>
internal sealed class SeaweedFSReferenceResolver(
    ResolveNamedIsolationScope resolveScope,
    ResolveNamedDeploymentTarget resolveTarget,
    AdmitDeploymentTargetForNewWorkload admitTarget,
    ChooseComputeProfile chooseCompute,
    ChooseStorageProfile chooseStorage,
    FindComputeProfileId findCompute,
    FindStorageProfileId findStorage
)
{
    /// <summary>
    ///     The first given field that the instance does not have, or null when it has all of them. A profile name that is
    ///     unknown gets the answer of any other profile, so it reveals nothing.
    /// </summary>
    public async Task<SeaweedFSFixedField?> FindFixedChangeAsync(
        SeaweedFSService instance,
        string computeProfileId,
        GivenSeaweedFSFixedFields given,
        CancellationToken cancellationToken)
    {
        if (given.Mode is { } mode && mode != instance.Spec.Mode)
            return SeaweedFSFixedField.Mode;
        if (given.Storage is { } storage)
        {
            if (storage.SizeGb != instance.Spec.Storage.SizeGb)
                return SeaweedFSFixedField.StorageSize;
            if (!ResourceTechnicalName.IsValid(storage.Profile) ||
                await findStorage(storage.Profile, cancellationToken) != instance.Spec.Storage.StorageProfileId)
                return SeaweedFSFixedField.StorageProfile;
        }

        return given.ComputeProfile is { } compute && (!ResourceTechnicalName.IsValid(compute) ||
            await findCompute(compute, cancellationToken) != computeProfileId)
            ? SeaweedFSFixedField.ComputeProfile
            : null;
    }

    public async Task<ResolveSeaweedFSReferencesOutcome> ResolveAsync(
        NamedSeaweedFSReferences names,
        CancellationToken cancellationToken)
    {
        string? scopeId = null;
        if (names.Placement.IsolationScope is { } scopeName)
        {
            if (!ResourceTechnicalName.IsValid(scopeName) || await resolveScope(
                    new NamedIsolationScopeRequest(names.TenantId, names.ResourceGroupId, scopeName),
                    cancellationToken) is not IsolationScopePlanningSnapshot scope)
                return Unavailable(SeaweedFSReference.IsolationScope, scopeName);
            scopeId = scope.IsolationScopeId;
        }

        string? targetId = null;
        if (names.Placement.DeploymentTarget is { } targetName)
        {
            if (!ResourceTechnicalName.IsValid(targetName))
                return Unavailable(SeaweedFSReference.DeploymentTarget, targetName);
            var found = await resolveTarget(
                new NamedDeploymentTargetRequest(
                    names.TenantId,
                    SeaweedFSResourceDeployment.ResourceType,
                    targetName),
                cancellationToken);
            if (found is DeploymentTargetNewWorkloadAdmissionError paused)
                return new SeaweedFSCommandError(paused);
            if (found is not DeploymentTargetLookupDto target)
                return Unavailable(SeaweedFSReference.DeploymentTarget, targetName);
            targetId = target.Id;
        }

        return await SelectAsync(
            new SeaweedFSReferenceIds(
                names.TenantId,
                names.ResourceGroupId,
                scopeId,
                targetId,
                names.Placement.ComputeProfile is { } computeName
                    ? new NamedComputeProfile(computeName)
                    : new DefaultComputeProfile(),
                new NamedStorageProfile(names.Storage.Profile),
                names.Storage.SizeGb),
            cancellationToken);
    }

    public Task<ResolveSeaweedFSReferencesOutcome> ResolveAcceptedAsync(
        string tenantId,
        AcceptedSeaweedFSReferences accepted,
        int storageSizeGb,
        CancellationToken cancellationToken) => SelectAsync(
        new SeaweedFSReferenceIds(
            tenantId,
            accepted.ResourceGroupId,
            accepted.IsolationScopeId,
            accepted.DeploymentTargetId,
            new AcceptedComputeProfile(accepted.ComputeProfileId),
            new AcceptedStorageProfile(accepted.StorageProfileId),
            storageSizeGb),
        cancellationToken);

    /// <summary>
    ///     Finishes each reference before it looks at the next one. Otherwise the answer for a later reference would tell
    ///     whether the profile named by an earlier one exists.
    /// </summary>
    private async Task<ResolveSeaweedFSReferencesOutcome> SelectAsync(
        SeaweedFSReferenceIds ids,
        CancellationToken cancellationToken)
    {
        var admitted = await admitTarget(
            new DeploymentTargetAdmissionRequest(
                ids.TenantId,
                SeaweedFSResourceDeployment.ResourceType,
                ids.IsolationScopeId,
                ids.DeploymentTargetId,
                DeploymentTargetRequiredCapabilities.None),
            cancellationToken);
        if (admitted is DeploymentTargetNewWorkloadAdmissionError targetError)
            return new SeaweedFSCommandError(targetError);
        var target = (DeploymentTargetLookupDto)admitted.Value;

        var chosenCompute = await chooseCompute(
            new ChooseComputeProfileRequest(
                ids.Compute,
                target.Id,
                ids.TenantId,
                SeaweedFSResourceDeployment.ResourceType),
            cancellationToken);
        if (chosenCompute is NamedComputeProfileUnavailable noCompute)
            return Unavailable(SeaweedFSReference.ComputeProfile, noCompute.TechnicalName);
        if (chosenCompute is ComputeProfileResolutionError computeError)
            return new SeaweedFSCommandError(computeError);
        var compute = (ResolvedComputeProfile)chosenCompute.Value;
        if (!string.IsNullOrWhiteSpace(compute.RuntimeClassName))
            return new SeaweedFSCommandError(new SeaweedFSRuntimeClassUnsupported());

        var chosenStorage = await chooseStorage(
            new ChooseStorageProfileRequest(
                ids.Storage,
                target.Id,
                ids.TenantId,
                SeaweedFSResourceDeployment.ResourceType,
                ids.StorageSizeGb),
            cancellationToken);
        if (chosenStorage is NamedStorageProfileUnavailable noStorage)
            return Unavailable(SeaweedFSReference.StorageProfile, noStorage.TechnicalName);
        if (chosenStorage is StorageProfileResolutionError storageError)
            return new SeaweedFSCommandError(storageError);

        return new SelectedSeaweedFSReferences(
            ids.ResourceGroupId,
            ids.IsolationScopeId,
            target,
            compute,
            (ResolvedStorageProfile)chosenStorage.Value,
            ids.StorageSizeGb);
    }

    private static SeaweedFSCommandError Unavailable(SeaweedFSReference reference, string name) =>
        new(new SeaweedFSReferenceUnavailable(reference, name));

    private sealed record SeaweedFSReferenceIds(
        string TenantId,
        string ResourceGroupId,
        string? IsolationScopeId,
        string? DeploymentTargetId,
        ComputeProfileChoice Compute,
        StorageProfileChoice Storage,
        int StorageSizeGb
    );
}
