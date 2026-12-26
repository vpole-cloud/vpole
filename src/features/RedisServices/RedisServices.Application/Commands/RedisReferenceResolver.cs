// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Workloads;

namespace Pole.Features.RedisServices.Application.Commands;

internal sealed record NamedRedisReferences(
    string TenantId,
    string ResourceGroupId,
    RedisPlacementSpec Placement,
    RedisStorageSpec Storage
);

/// <summary>What a new service will use. Its placement repeats the checks and locks these values when it is created.</summary>
internal sealed record SelectedRedisReferences(
    string ResourceGroupId,
    string? IsolationScopeId,
    DeploymentTargetLookupDto Target,
    ResolvedComputeProfile Compute,
    ResolvedStorageProfile Storage,
    int StorageSizeGb
)
{
    public RedisQuotaInput QuotaInput => RedisQuotaInput.Create(Compute.Requests.CpuMillis, Compute.Requests.MemoryMi);
}

internal union ResolveRedisReferencesOutcome(SelectedRedisReferences, RedisCommandError);

/// <summary>The compute profile of an existing service: by name, by accepted ID, or the current one.</summary>
internal sealed record RedisComputeSelection(
    string TenantId,
    string? Name,
    string? AcceptedId,
    ResourceDeploymentPlanningItem Current
);

internal union SelectRedisComputeOutcome(ResourceDeploymentComputeConfiguration, RedisCommandError);

/// <summary>
///     Turns the names or accepted IDs of a command into what the service will use. The owners of the references answer
///     for a name; this class sets the order and turns their answers into those of a Redis command.
/// </summary>
internal sealed class RedisReferenceResolver(
    ResolveNamedIsolationScope resolveScope,
    ResolveNamedDeploymentTarget resolveTarget,
    AdmitDeploymentTargetForNewWorkload admitTarget,
    ChooseComputeProfile chooseCompute,
    ChangeComputeProfile changeCompute,
    ChooseStorageProfile chooseStorage,
    FindStorageProfileId findStorage
)
{
    public async Task<ResolveRedisReferencesOutcome> ResolveAsync(
        NamedRedisReferences names,
        CancellationToken cancellationToken)
    {
        string? scopeId = null;
        if (names.Placement.IsolationScope is { } scopeName)
        {
            if (!ResourceTechnicalName.IsValid(scopeName) || await resolveScope(
                    new NamedIsolationScopeRequest(names.TenantId, names.ResourceGroupId, scopeName),
                    cancellationToken) is not IsolationScopePlanningSnapshot scope)
                return Unavailable(RedisReference.IsolationScope, scopeName);
            scopeId = scope.IsolationScopeId;
        }

        string? targetId = null;
        if (names.Placement.DeploymentTarget is { } targetName)
        {
            if (!ResourceTechnicalName.IsValid(targetName))
                return Unavailable(RedisReference.DeploymentTarget, targetName);
            var found = await resolveTarget(
                new NamedDeploymentTargetRequest(
                    names.TenantId,
                    RedisResourceDeployment.ResourceType,
                    targetName),
                cancellationToken);
            if (found is DeploymentTargetNewWorkloadAdmissionError paused)
                return new RedisCommandError(paused);
            if (found is not DeploymentTargetLookupDto target)
                return Unavailable(RedisReference.DeploymentTarget, targetName);
            targetId = target.Id;
        }

        return await SelectAsync(
            new RedisReferenceIds(
                names.TenantId,
                names.ResourceGroupId,
                scopeId,
                targetId,
                ChooseCompute(null, names.Placement.ComputeProfile),
                new NamedStorageProfile(names.Storage.Profile),
                names.Storage.SizeGb),
            cancellationToken);
    }

    public Task<ResolveRedisReferencesOutcome> ResolveAcceptedAsync(
        string tenantId,
        AcceptedRedisReferences accepted,
        int storageSizeGb,
        CancellationToken cancellationToken) => SelectAsync(
        new RedisReferenceIds(
            tenantId,
            accepted.ResourceGroupId,
            accepted.IsolationScopeId,
            accepted.DeploymentTargetId,
            new AcceptedComputeProfile(accepted.ComputeProfileId),
            new AcceptedStorageProfile(accepted.StorageProfileId),
            storageSizeGb),
        cancellationToken);

    /// <summary>A placement keeps the values of the profile it already uses, even when that profile is closed now.</summary>
    public async Task<SelectRedisComputeOutcome> SelectComputeAsync(
        RedisComputeSelection selection,
        CancellationToken cancellationToken)
    {
        var current = selection.Current;
        return await changeCompute(
                current.Compute.ComputeProfileId,
                new ChooseComputeProfileRequest(
                    ChooseCompute(selection.AcceptedId, selection.Name),
                    current.DeploymentTargetId,
                    selection.TenantId,
                    RedisResourceDeployment.ResourceType),
                cancellationToken) switch
            {
                ComputeProfileKept => current.Compute,
                ResolvedComputeProfile compute => compute.ToResourceDeploymentConfiguration(),
                NamedComputeProfileUnavailable unavailable => Unavailable(
                    RedisReference.ComputeProfile,
                    unavailable.TechnicalName),
                ComputeProfileResolutionError error => new RedisCommandError(error),
            };
    }

    /// <summary>
    ///     Why the service cannot have this storage, or null when it already has it. A name that is unknown gets the
    ///     answer of any other profile, so it reveals nothing.
    /// </summary>
    public async Task<RedisCommandError?> FindStorageChangeAsync(
        Redis redis,
        RedisStorageSpec storage,
        CancellationToken cancellationToken)
    {
        if (!ResourceTechnicalName.IsValid(storage.Profile) || await findStorage(storage.Profile, cancellationToken) !=
            redis.Spec.Storage.StorageProfileId)
            return new RedisCommandError(new RedisStorageProfileChangeNotAllowed(redis.Id));

        if (storage.SizeGb != redis.Spec.Storage.SizeGb)
            return new RedisCommandError(new RedisStorageResizeUnsupported(redis.Id));

        return null;
    }

    /// <summary>
    ///     Finishes each reference before it looks at the next one. Otherwise the answer for a later reference would tell
    ///     whether the profile named by an earlier one exists.
    /// </summary>
    private async Task<ResolveRedisReferencesOutcome> SelectAsync(
        RedisReferenceIds ids,
        CancellationToken cancellationToken)
    {
        var admitted = await admitTarget(
            new DeploymentTargetAdmissionRequest(
                ids.TenantId,
                RedisResourceDeployment.ResourceType,
                ids.IsolationScopeId,
                ids.DeploymentTargetId,
                DeploymentTargetRequiredCapabilities.None),
            cancellationToken);
        if (admitted is DeploymentTargetNewWorkloadAdmissionError targetError)
            return new RedisCommandError(targetError);
        var target = (DeploymentTargetLookupDto)admitted.Value;

        var chosenCompute = await chooseCompute(
            new ChooseComputeProfileRequest(ids.Compute, target.Id, ids.TenantId, RedisResourceDeployment.ResourceType),
            cancellationToken);
        if (chosenCompute is NamedComputeProfileUnavailable noCompute)
            return Unavailable(RedisReference.ComputeProfile, noCompute.TechnicalName);
        if (chosenCompute is ComputeProfileResolutionError computeError)
            return new RedisCommandError(computeError);

        var chosenStorage = await chooseStorage(
            new ChooseStorageProfileRequest(
                ids.Storage,
                target.Id,
                ids.TenantId,
                RedisResourceDeployment.ResourceType,
                ids.StorageSizeGb),
            cancellationToken);
        if (chosenStorage is NamedStorageProfileUnavailable noStorage)
            return Unavailable(RedisReference.StorageProfile, noStorage.TechnicalName);
        if (chosenStorage is StorageProfileResolutionError storageError)
            return new RedisCommandError(storageError);

        return new SelectedRedisReferences(
            ids.ResourceGroupId,
            ids.IsolationScopeId,
            target,
            (ResolvedComputeProfile)chosenCompute.Value,
            (ResolvedStorageProfile)chosenStorage.Value,
            ids.StorageSizeGb);
    }

    /// <summary>An accepted ID wins over a name.</summary>
    private static ComputeProfileChoice ChooseCompute(string? acceptedId, string? name) => (acceptedId, name) switch
    {
        ({ } id, _) => new AcceptedComputeProfile(id),
        (null, { } technicalName) => new NamedComputeProfile(technicalName),
        (null, null) => new DefaultComputeProfile(),
    };

    private static RedisCommandError Unavailable(RedisReference reference, string name) =>
        new(new RedisReferenceUnavailable(reference, name));

    private sealed record RedisReferenceIds(
        string TenantId,
        string ResourceGroupId,
        string? IsolationScopeId,
        string? DeploymentTargetId,
        ComputeProfileChoice Compute,
        StorageProfileChoice Storage,
        int StorageSizeGb
    );
}
