// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Tests.Integration.Infrastructure;

internal static class PlacementReadExtensions
{
    /// <summary>Runs what another writer does between a command's read of its placement and its transaction.</summary>
    public static void AfterPlacementRead(
        this IServiceCollection services,
        Func<ResourceDeploymentPlanningRequest, CancellationToken, Task> interrupt)
    {
        var registered = services.Last(item => item.ServiceType == typeof(LoadSinglePlacement)).ImplementationFactory!;
        services.AddScoped<LoadSinglePlacement>(provider => async (request, token) =>
        {
            var placement = await ((LoadSinglePlacement)registered(provider))(request, token);
            await interrupt(request, token);
            return placement;
        });
    }
}
