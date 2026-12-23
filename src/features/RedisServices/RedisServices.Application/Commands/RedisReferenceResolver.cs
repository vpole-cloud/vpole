// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.RedisServices.Application.Common;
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
///     Turns the names or accepted IDs of a command into what the service will use. A name that is malformed, unknown or
///     closed to the tenant gets one answer, so guessing names reveals nothing about the profiles of other tenants.
/// </summary>
internal sealed class RedisReferenceResolver(
    ResolveNamedIsolationScope resolveScope,
    ResolveNamedDeploymentTarget resolveTarget,
    AdmitDeploymentTargetForNewWorkload admitTarget,
    FindComputeProfileId findCompute,
    ResolveComputeProfile resolveCompute,
    FindStorageProfileId findStorage,
    ResolveStorageProfile resolveStorage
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
            if (!ResourceTechnicalName.IsValid(targetName) || await resolveTarget(
                    new NamedDeploymentTargetRequest(
                        names.TenantId,
                        RedisResourceDeployment.ResourceType,
                        targetName),
                    cancellationToken) is not DeploymentTargetLookupDto target)
                return Unavailable(RedisReference.DeploymentTarget, targetName);
            targetId = target.Id;
        }

        string? computeId = null;
        if (names.Placement.ComputeProfile is { } computeName &&
            (computeId = await FindComputeAsync(computeName, cancellationToken)) is null)
            return Unavailable(RedisReference.ComputeProfile, computeName);

        var storageName = names.Storage.Profile;
        if (!ResourceTechnicalName.IsValid(storageName) ||
            await findStorage(storageName, cancellationToken) is not { } storageId)
            return Unavailable(RedisReference.StorageProfile, storageName);

        var selected = await SelectAsync(
            new RedisReferenceIds(
                names.TenantId,
                names.ResourceGroupId,
                scopeId,
                targetId,
                computeId,
                storageId,
                names.Storage.SizeGb),
            cancellationToken);
        if (selected is RedisCommandError { Value: ComputeProfileResolutionError computeError } &&
            names.Placement.ComputeProfile is { } refusedCompute && computeError.ConcernsHiddenProfile())
            return Unavailable(RedisReference.ComputeProfile, refusedCompute);
        if (selected is RedisCommandError { Value: StorageProfileResolutionError storageError } &&
            storageError.ConcernsHiddenProfile())
            return Unavailable(RedisReference.StorageProfile, storageName);
        return selected;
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
            accepted.ComputeProfileId,
            accepted.StorageProfileId,
            storageSizeGb),
        cancellationToken);

    /// <summary>A placement keeps the values of the profile it already uses, even when that profile is closed now.</summary>
    public async Task<SelectRedisComputeOutcome> SelectComputeAsync(
        RedisComputeSelection selection,
        CancellationToken cancellationToken)
    {
        var profileId = selection.AcceptedId;
        if (profileId is null && selection.Name is { } name &&
            (profileId = await FindComputeAsync(name, cancellationToken)) is null)
            return Unavailable(RedisReference.ComputeProfile, name);

        var current = selection.Current;
        if (profileId is null || profileId == current.Compute.ComputeProfileId)
            return current.Compute;

        return await resolveCompute(
                new ComputeProfileResolutionRequest(
                    profileId,
                    current.DeploymentTargetId,
                    selection.TenantId,
                    RedisResourceDeployment.ResourceType),
                cancellationToken) switch
            {
                ResolvedComputeProfile compute => compute.ToResourceDeploymentConfiguration(),
                ComputeProfileResolutionError error => selection is { AcceptedId: null, Name: { } refused } &&
                    error.ConcernsHiddenProfile()
                        ? Unavailable(RedisReference.ComputeProfile, refused)
                        : new RedisCommandError(error),
            };
    }

    private async Task<string?> FindComputeAsync(string name, CancellationToken cancellationToken) =>
        ResourceTechnicalName.IsValid(name) ? await findCompute(name, cancellationToken) : null;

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

        var computeResult = await resolveCompute(
            new ComputeProfileResolutionRequest(
                ids.ComputeProfileId,
                target.Id,
                ids.TenantId,
                RedisResourceDeployment.ResourceType),
            cancellationToken);
        if (computeResult is ComputeProfileResolutionError computeError)
            return new RedisCommandError(computeError);

        var storageResult = await resolveStorage(
            new StorageProfileResolutionRequest(
                ids.StorageProfileId,
                target.Id,
                ids.TenantId,
                RedisResourceDeployment.ResourceType,
                ids.StorageSizeGb),
            cancellationToken);
        if (storageResult is StorageProfileResolutionError storageError)
            return new RedisCommandError(storageError);

        return new SelectedRedisReferences(
            ids.ResourceGroupId,
            ids.IsolationScopeId,
            target,
            (ResolvedComputeProfile)computeResult.Value,
            (ResolvedStorageProfile)storageResult.Value,
            ids.StorageSizeGb);
    }

    private static RedisCommandError Unavailable(RedisReference reference, string name) =>
        new(new RedisReferenceUnavailable(reference, name));

    private sealed record RedisReferenceIds(
        string TenantId,
        string ResourceGroupId,
        string? IsolationScopeId,
        string? DeploymentTargetId,
        string? ComputeProfileId,
        string StorageProfileId,
        int StorageSizeGb
    );
}
