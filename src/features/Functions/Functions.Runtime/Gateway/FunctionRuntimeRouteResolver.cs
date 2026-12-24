// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Functions.Application.Runtime.Gateway;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Runtime.Gateway;

public sealed record ResolvedFunctionHttpRoute(
    FunctionApp App,
    FunctionRevision Revision,
    FunctionHttpRouteBinding Route
);

public union FunctionRuntimeRouteResolution(
    ResolvedFunctionHttpRoute,
    FunctionHttpMethodNotAllowed,
    FunctionHttpRouteNotFound);

public interface IFunctionRuntimeRouteResolver
{
    Task<FunctionRuntimeRouteResolution> ResolveAsync(
        string functionRoute,
        string handlerPath,
        string method,
        FunctionExposure exposure,
        CancellationToken cancellationToken = default);
}

public sealed class FunctionRuntimeRouteResolver(
    LoadFunctionRuntimeRouteTarget loadRouteTarget
) : IFunctionRuntimeRouteResolver
{
    public async Task<FunctionRuntimeRouteResolution> ResolveAsync(
        string functionRoute,
        string handlerPath,
        string method,
        FunctionExposure exposure,
        CancellationToken cancellationToken = default)
    {
        var normalizedRoute = functionRoute.Trim().ToLowerInvariant();
        if (normalizedRoute.Length == 0)
            return new FunctionHttpRouteNotFound();

        // Promotion updates the binding, app and revision atomically. A retry avoids a
        // transient miss if a read happens while the transaction is becoming visible.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var resolved = await TryResolveAsync(normalizedRoute, handlerPath, method, exposure, cancellationToken);
            if (resolved is not FunctionHttpRouteNotFound)
                return resolved;
        }

        return new FunctionHttpRouteNotFound();
    }

    private async Task<FunctionRuntimeRouteResolution> TryResolveAsync(
        string normalizedRoute,
        string handlerPath,
        string method,
        FunctionExposure exposure,
        CancellationToken cancellationToken)
    {
        var target = await loadRouteTarget(normalizedRoute, cancellationToken);
        if (target is null)
            return new FunctionHttpRouteNotFound();

        return FunctionHttpRouteMatcher.Match(target.Binding.HttpRoutes, handlerPath, method, exposure) switch
        {
            FunctionHttpRouteBinding route => new ResolvedFunctionHttpRoute(target.App, target.Revision, route),
            FunctionHttpMethodNotAllowed notAllowed => notAllowed,
            FunctionHttpRouteNotFound notFound => notFound,
        };
    }
}
