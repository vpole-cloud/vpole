// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Cli.Api;

namespace Pole.Cli.Forwarding;

/// <summary>One endpoint of one deployment that a grant opens.</summary>
internal sealed record ForwardRoute(
    string GrantId,
    string Kind,
    string Name,
    string DeploymentId,
    string EndpointId,
    string EndpointName,
    DateTimeOffset ExpiresAtUtc
);

internal static class ForwardRoutes
{
    /// <summary>The routes that can be opened now, or null when the server does not say which ones can.</summary>
    public static IReadOnlyList<ForwardRoute>? FromOwnGrants(IReadOnlyList<PrivateAccessGrantDto> grants)
    {
        if (grants.Any(grant => grant.Available is null))
            return null;
        return Usable(
            grants.Where(grant => grant is { Available: true, Revoked: false } &&
                    !string.IsNullOrWhiteSpace(grant.ResourceKind) && !string.IsNullOrWhiteSpace(grant.ResourceName))
                .Select(grant => new ForwardRoute(
                    grant.Id,
                    grant.ResourceKind!,
                    grant.ResourceName!,
                    grant.ResourceDeploymentId,
                    grant.EndpointId,
                    EndpointName(grant.EndpointName, grant.EndpointId),
                    grant.ExpiresAtUtc)));
    }

    public static IReadOnlyList<ForwardRoute> FromResourceGrants(
        string kind,
        string name,
        string? endpoint,
        IReadOnlyList<PrivateAccessResourceGrantDto> grants) => Usable(
        grants.Select(grant => new ForwardRoute(
                grant.GrantId,
                kind,
                name,
                grant.ResourceDeploymentId,
                grant.EndpointId,
                EndpointName(grant.EndpointName, grant.EndpointId),
                grant.ExpiresAtUtc))
            .Where(route => endpoint is null || route.EndpointId == endpoint || route.EndpointName == endpoint));

    /// <summary>Several grants for the same route are no choice: the one that expires last is used.</summary>
    private static IReadOnlyList<ForwardRoute> Usable(IEnumerable<ForwardRoute> routes) => routes
        .Where(route => !string.IsNullOrWhiteSpace(route.GrantId) && !string.IsNullOrWhiteSpace(route.DeploymentId) &&
            !string.IsNullOrWhiteSpace(route.EndpointId) && route.ExpiresAtUtc > DateTimeOffset.UtcNow)
        .GroupBy(route => (route.Kind, route.Name, route.DeploymentId, route.EndpointId))
        .Select(sameRoute => sameRoute.MaxBy(route => route.ExpiresAtUtc)!)
        .OrderBy(route => route.Kind, StringComparer.Ordinal)
        .ThenBy(route => route.Name, StringComparer.Ordinal)
        .ThenBy(route => route.EndpointName, StringComparer.Ordinal)
        .ToArray();

    private static string EndpointName(string? name, string id) => string.IsNullOrWhiteSpace(name) ? id : name;
}
