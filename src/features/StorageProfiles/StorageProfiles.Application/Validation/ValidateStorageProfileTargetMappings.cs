// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.StorageProfiles.Application.Common;
using Pole.Features.StorageProfiles.Application.Discovery;
using Pole.Features.StorageProfiles.Domain;

namespace Pole.Features.StorageProfiles.Application.Validation;

public sealed record StorageProfileTargetMappingsValid;

public union ValidateStorageProfileTargetMappingsOutcome(
    StorageProfileTargetMappingsValid,
    StorageProfileTargetMappingsInvalid,
    KubernetesStorageDiscoveryUnavailable);

/// <summary>
///     Checks the mappings of <paramref name="profile" /> against their clusters. A mapping that
///     <paramref name="current" /> already has is fixed and is not checked again, so an unavailable target does not
///     block other changes to the profile.
/// </summary>
public delegate Task<ValidateStorageProfileTargetMappingsOutcome> ValidateStorageProfileTargetMappings(
    StorageProfile profile,
    StorageProfile? current,
    CancellationToken cancellationToken = default);

internal sealed class KubernetesStorageProfileTargetMappingValidator(
    DiscoverKubernetesStorageClassNames discoverStorageClassNames
)
{
    private const int MaximumConcurrentTargetQueries = 4;

    public async Task<ValidateStorageProfileTargetMappingsOutcome> InvokeAsync(
        StorageProfile profile,
        StorageProfile? current,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var existingTargetIds = (current?.TargetMappings ?? []).Select(mapping => mapping.DeploymentTargetId)
            .ToHashSet(StringComparer.Ordinal);

        using var concurrencyGate = new SemaphoreSlim(MaximumConcurrentTargetQueries);
        var checks = profile.TargetMappings
            .Select((mapping, index) => (Mapping: mapping, Index: index))
            .Where(item => !existingTargetIds.Contains(item.Mapping.DeploymentTargetId))
            .Select(item => CheckAsync(item.Index, item.Mapping, concurrencyGate, cancellationToken))
            .ToArray();
        var outcomes = await Task.WhenAll(checks);

        var unavailable = outcomes.Where(outcome => outcome.DiscoveryUnavailable is not null)
            .OrderBy(outcome => outcome.Index)
            .FirstOrDefault();
        if (unavailable?.DiscoveryUnavailable is { } discoveryUnavailable)
            return discoveryUnavailable;

        var errors = outcomes.Where(outcome => !outcome.IsKnown)
            .OrderBy(outcome => outcome.Index)
            .ToDictionary(
                outcome => $"{StorageProfileTargetMappingsInvalid.Field}[{outcome.Index}]." +
                    nameof(StorageProfileTargetMappingRequestBody.StorageClassName),
                outcome => new[]
                {
                    $"Storage class '{outcome.StorageClassName}' was not found in " +
                    $"deployment target '{outcome.DeploymentTargetId}'.",
                });
        return errors.Count == 0
            ? new StorageProfileTargetMappingsValid()
            : new StorageProfileTargetMappingsInvalid(errors);
    }

    private async Task<ValidationOutcome> CheckAsync(
        int index,
        StorageProfileTargetMapping mapping,
        SemaphoreSlim concurrencyGate,
        CancellationToken cancellationToken)
    {
        await concurrencyGate.WaitAsync(cancellationToken);
        try
        {
            var discovered = await discoverStorageClassNames(mapping.DeploymentTargetId, cancellationToken);
            if (discovered is KubernetesStorageDiscoveryUnavailable error)
                return new ValidationOutcome(
                    index,
                    mapping.DeploymentTargetId,
                    mapping.StorageClassName,
                    IsKnown: false,
                    error);

            var knownStorageClasses = (IReadOnlySet<string>)discovered.Value;
            return new ValidationOutcome(
                index,
                mapping.DeploymentTargetId,
                mapping.StorageClassName,
                knownStorageClasses.Contains(mapping.StorageClassName),
                DiscoveryUnavailable: null);
        }
        finally
        {
            concurrencyGate.Release();
        }
    }

    private sealed record ValidationOutcome(
        int Index,
        string DeploymentTargetId,
        string StorageClassName,
        bool IsKnown,
        KubernetesStorageDiscoveryUnavailable? DiscoveryUnavailable
    );
}
