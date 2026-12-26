// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.StorageProfiles.Contracts;
using Pole.Workloads;

namespace Pole.Features.StorageProfiles.Application.Resolution;

internal sealed class StorageProfileChooser(
    FindStorageProfileId find,
    ResolveStorageProfile resolve
)
{
    public Task<ChooseStorageProfileOutcome> ChooseAsync(
        ChooseStorageProfileRequest request,
        CancellationToken cancellationToken) => request.Choice switch
    {
        AcceptedStorageProfile accepted => ResolveAcceptedAsync(request, accepted, cancellationToken),
        NamedStorageProfile named => ResolveNamedAsync(request, named, cancellationToken),
    };

    private async Task<ChooseStorageProfileOutcome> ResolveAcceptedAsync(
        ChooseStorageProfileRequest request,
        AcceptedStorageProfile accepted,
        CancellationToken cancellationToken) => await resolve(
            Resolution(request, accepted.StorageProfileId),
            cancellationToken) switch
        {
            ResolvedStorageProfile resolved => resolved,
            StorageProfileResolutionError error => error,
        };

    private async Task<ChooseStorageProfileOutcome> ResolveNamedAsync(
        ChooseStorageProfileRequest request,
        NamedStorageProfile named,
        CancellationToken cancellationToken)
    {
        if (!ResourceTechnicalName.IsValid(named.TechnicalName) ||
            await find(named.TechnicalName, cancellationToken) is not { } profileId)
            return new NamedStorageProfileUnavailable(named.TechnicalName);

        return await resolve(Resolution(request, profileId), cancellationToken) switch
        {
            ResolvedStorageProfile resolved => resolved,
            StorageProfileResolutionError error => error.ConcernsHiddenProfile()
                ? new NamedStorageProfileUnavailable(named.TechnicalName)
                : error,
        };
    }

    private static StorageProfileResolutionRequest Resolution(ChooseStorageProfileRequest request, string profileId) =>
        new(profileId, request.DeploymentTargetId, request.TenantId, request.ResourceType, request.SizeGb);
}
