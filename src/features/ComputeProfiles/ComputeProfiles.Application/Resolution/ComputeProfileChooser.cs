// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ComputeProfiles.Contracts;
using Pole.Workloads;

namespace Pole.Features.ComputeProfiles.Application.Resolution;

internal sealed class ComputeProfileChooser(
    FindComputeProfileId find,
    ResolveComputeProfile resolve
)
{
    public async Task<ChooseComputeProfileOutcome> ChooseAsync(
        ChooseComputeProfileRequest request,
        CancellationToken cancellationToken) => await ResolveAsync(
        request,
        await FindAsync(request.Choice, cancellationToken),
        cancellationToken);

    public async Task<ChangeComputeProfileOutcome> ChangeAsync(
        string currentComputeProfileId,
        ChooseComputeProfileRequest request,
        CancellationToken cancellationToken)
    {
        var profileId = await FindAsync(request.Choice, cancellationToken);
        if (request.Choice is DefaultComputeProfile || profileId == currentComputeProfileId)
            return new ComputeProfileKept();

        return await ResolveAsync(request, profileId, cancellationToken) switch
        {
            ResolvedComputeProfile resolved => resolved,
            NamedComputeProfileUnavailable unavailable => unavailable,
            ComputeProfileResolutionError error => error,
        };
    }

    private async Task<string?> FindAsync(ComputeProfileChoice choice, CancellationToken cancellationToken) =>
        choice switch
        {
            AcceptedComputeProfile accepted => accepted.ComputeProfileId,
            NamedComputeProfile named => ResourceTechnicalName.IsValid(named.TechnicalName)
                ? await find(named.TechnicalName, cancellationToken)
                : null,
            DefaultComputeProfile => null,
        };

    private async Task<ChooseComputeProfileOutcome> ResolveAsync(
        ChooseComputeProfileRequest request,
        string? profileId,
        CancellationToken cancellationToken)
    {
        // Without an ID the resolution would take the default profile, which nobody asked for.
        if (profileId is null && request.Choice is NamedComputeProfile unknown)
            return new NamedComputeProfileUnavailable(unknown.TechnicalName);

        return await resolve(
                new ComputeProfileResolutionRequest(
                    profileId,
                    request.DeploymentTargetId,
                    request.TenantId,
                    request.ResourceType),
                cancellationToken) switch
            {
                ResolvedComputeProfile resolved => resolved,
                ComputeProfileResolutionError error => request.Choice is NamedComputeProfile named &&
                    error.ConcernsHiddenProfile()
                        ? new NamedComputeProfileUnavailable(named.TechnicalName)
                        : error,
            };
    }
}
