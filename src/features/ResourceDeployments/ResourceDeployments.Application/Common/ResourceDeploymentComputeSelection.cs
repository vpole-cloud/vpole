// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;

namespace Pole.Features.ResourceDeployments.Application.Common;

internal sealed record ComputeReplacement(
    ResourceDeployment Current,
    ResourceDeploymentComputeConfiguration? Requested
);

/// <summary>The compute values that each placement must store, by placement ID.</summary>
internal sealed record SelectedCompute(
    IReadOnlyDictionary<string, ResolvedComputeConfiguration> ByDeploymentId
);

internal union SelectComputeOutcome(SelectedCompute, ResourceDeploymentComputeConfigurationChanged);

/// <summary>
///     Applies the selection rule to existing placements of one resource. A profile that the placement already uses
///     keeps its stored values, even when the profile is no longer available. Another profile is a new selection:
///     it must be available and is locked in the transaction. The requests and limits always come from the caller,
///     because a function sets its own.
/// </summary>
internal sealed class ResourceDeploymentComputeSelection(
    FenceResolvedComputeProfiles fenceProfiles
)
{
    public async Task<SelectComputeOutcome> SelectAsync(
        IReadOnlyList<ComputeReplacement> replacements,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var selected = replacements.ToDictionary(
            item => item.Current.Id,
            item => item.Requested is { } requested
                ? item.Current.ResolvedPlacement.Compute.WithResourcesOf(requested)
                : item.Current.ResolvedPlacement.Compute,
            StringComparer.Ordinal);
        var changes = replacements.Where(item =>
                item.Requested is { } requested &&
                !item.Current.ResolvedPlacement.Compute.Uses(requested.ComputeProfileId))
            .ToArray();
        if (changes.Length == 0)
            return new SelectedCompute(selected);

        var requests = changes.Select(item => new ComputeProfileResolutionFenceRequest(
                item.Requested!.ComputeProfileId,
                item.Current.ResolvedPlacement.DeploymentTargetId,
                item.Current.TenantId,
                ResourceTypeId.Create(item.Current.ResourceType)))
            .ToArray();
        if (await fenceProfiles(requests, session, cancellationToken) is not ComputeProfilesFenced fenced)
            return new ResourceDeploymentComputeConfigurationChanged(
                requests.Select(request => request.ComputeProfileId).Distinct(StringComparer.Ordinal).ToArray());

        foreach (var (change, profile) in changes.Zip(fenced.Profiles))
            selected[change.Current.Id] = profile.ToDomain().WithResourcesOf(change.Requested!);
        return new SelectedCompute(selected);
    }
}
