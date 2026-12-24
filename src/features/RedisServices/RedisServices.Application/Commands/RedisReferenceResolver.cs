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

        return await SelectAsync(
            new RedisReferenceIds(
                names.TenantId,
                names.ResourceGroupId,
                scopeId,
                targetId,
                new ProfileChoice(Name: names.Placement.ComputeProfile),
                new ProfileChoice(Name: names.Storage.Profile),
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
            new ProfileChoice(accepted.ComputeProfileId),
            new ProfileChoice(accepted.StorageProfileId),
            storageSizeGb),
        cancellationToken);

    /// <summary>A placement keeps the values of the profile it already uses, even when that profile is closed now.</summary>
    public async Task<SelectRedisComputeOutcome> SelectComputeAsync(
        RedisComputeSelection selection,
        CancellationToken cancellationToken)
    {
        var current = selection.Current;
        var choice = new ProfileChoice(selection.AcceptedId, selection.Name);
        var profileId = await FindComputeAsync(choice, cancellationToken);
        if (choice.IsDefault || profileId == current.Compute.ComputeProfileId)
            return current.Compute;

        return await ResolveComputeAsync(
            choice,
            new ComputeProfileResolutionRequest(
                profileId,
                current.DeploymentTargetId,
                selection.TenantId,
                RedisResourceDeployment.ResourceType),
            cancellationToken) switch
        {
            ResolvedComputeProfile compute => compute.ToResourceDeploymentConfiguration(),
            RedisCommandError error => error,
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
        if (await FindStorageAsync(new ProfileChoice(Name: storage.Profile), cancellationToken) !=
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

        var compute = await ResolveComputeAsync(
            ids.Compute,
            new ComputeProfileResolutionRequest(
                await FindComputeAsync(ids.Compute, cancellationToken),
                target.Id,
                ids.TenantId,
                RedisResourceDeployment.ResourceType),
            cancellationToken);
        if (compute is RedisCommandError computeError)
            return computeError;

        var storage = await ResolveStorageAsync(ids, target.Id, cancellationToken);
        if (storage is RedisCommandError storageError)
            return storageError;

        return new SelectedRedisReferences(
            ids.ResourceGroupId,
            ids.IsolationScopeId,
            target,
            (ResolvedComputeProfile)compute.Value,
            (ResolvedStorageProfile)storage.Value,
            ids.StorageSizeGb);
    }

    private async Task<string?> FindComputeAsync(ProfileChoice choice, CancellationToken cancellationToken) =>
        choice.Id ?? (ResourceTechnicalName.IsValid(choice.Name)
            ? await findCompute(choice.Name!, cancellationToken)
            : null);

    private async Task<string?> FindStorageAsync(ProfileChoice choice, CancellationToken cancellationToken) =>
        choice.Id ?? (ResourceTechnicalName.IsValid(choice.Name)
            ? await findStorage(choice.Name!, cancellationToken)
            : null);

    private async Task<ComputeOutcome> ResolveComputeAsync(
        ProfileChoice choice,
        ComputeProfileResolutionRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ComputeProfileId is null && choice.Name is { } unknown)
            return Unavailable(RedisReference.ComputeProfile, unknown);

        return await resolveCompute(request, cancellationToken) switch
        {
            ResolvedComputeProfile compute => compute,
            ComputeProfileResolutionError error => choice.GuessableName is { } name && error.ConcernsHiddenProfile()
                ? Unavailable(RedisReference.ComputeProfile, name)
                : new RedisCommandError(error),
        };
    }

    private async Task<StorageOutcome> ResolveStorageAsync(
        RedisReferenceIds ids,
        string targetId,
        CancellationToken cancellationToken)
    {
        var choice = ids.Storage;
        var profileId = await FindStorageAsync(choice, cancellationToken);
        if (profileId is null)
            return Unavailable(RedisReference.StorageProfile, choice.Name ?? "");

        return await resolveStorage(
                new StorageProfileResolutionRequest(
                    profileId,
                    targetId,
                    ids.TenantId,
                    RedisResourceDeployment.ResourceType,
                    ids.StorageSizeGb),
                cancellationToken) switch
            {
                ResolvedStorageProfile storage => storage,
                StorageProfileResolutionError error => choice.GuessableName is { } name && error.ConcernsHiddenProfile()
                    ? Unavailable(RedisReference.StorageProfile, name)
                    : new RedisCommandError(error),
            };
    }

    private static RedisCommandError Unavailable(RedisReference reference, string name) =>
        new(new RedisReferenceUnavailable(reference, name));

    private sealed record RedisReferenceIds(
        string TenantId,
        string ResourceGroupId,
        string? IsolationScopeId,
        string? DeploymentTargetId,
        ProfileChoice Compute,
        ProfileChoice Storage,
        int StorageSizeGb
    );

    /// <summary>A profile by accepted ID or by name; with neither, the default one. An ID wins over a name.</summary>
    private sealed record ProfileChoice(
        string? Id = null,
        string? Name = null
    )
    {
        public bool IsDefault => Id is null && Name is null;

        /// <summary>The name when it is what selected the profile.</summary>
        public string? GuessableName => Id is null ? Name : null;
    }

    private union ComputeOutcome(ResolvedComputeProfile, RedisCommandError);

    private union StorageOutcome(ResolvedStorageProfile, RedisCommandError);
}
