// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Endpoints.Releases;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Application.Releases;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Connections;

/// <summary>
///     A connection gives the service values of its destination, such as a host or a database name, so a service may
///     start to use one only when the caller can read it: in its source's and its destination's group. A value the
///     service already uses stays, so a caller who cannot read the destination can still change the rest of the
///     service; another value of the same connection is a new use.
/// </summary>
internal static class WebServiceConnectionTargets
{
    public static IEnumerable<ResourceTarget> NewlyUsed(WebServiceConfig current, WebServiceConfig desired) => desired
        .ConnectionEnvironmentReferences
        .Values
        .Except(current.ConnectionEnvironmentReferences.Values)
        .Select(reference => reference.ConnectionId)
        .Distinct(StringComparer.Ordinal)
        .Select(connectionId => ResourceTarget.Named(
            ResourceConnectionResourceType.Id.Value,
            connectionId,
            ResourceAccess.Read,
            "Body.Spec.Config.ConnectionEnvironmentReferences"));
}

internal sealed class UpdateWebServiceTargets(
    LoadWebServiceById loadWebServiceById
) : IStoredResourceTargets<UpdateWebServiceRequest>
{
    public async Task<IReadOnlyList<ResourceTarget>> ResolveAsync(
        UpdateWebServiceRequest operation,
        CancellationToken cancellationToken)
    {
        var desired = operation.Body.Spec.Config.ToDomain();
        if (desired.ConnectionEnvironmentReferences.IsEmpty ||
            await loadWebServiceById(operation.TenantId, operation.Id, cancellationToken) is not { } current)
            return [];
        return [.. WebServiceConnectionTargets.NewlyUsed(current.Spec.Config, desired)];
    }
}

/// <summary>
///     A rollback restores the connections of an old release, so one the service does not use now needs the same read
///     access as in an update. The release history lists them, so the 404 can name the connection to the caller.
/// </summary>
internal sealed class RollbackWebServiceTargets(
    LoadWebServiceById loadWebServiceById,
    LoadSucceededWebServiceRelease loadSucceededWebServiceRelease
) : IStoredResourceTargets<RollbackWebServiceRequest>
{
    public async Task<IReadOnlyList<ResourceTarget>> ResolveAsync(
        RollbackWebServiceRequest operation,
        CancellationToken cancellationToken)
    {
        var release = await loadSucceededWebServiceRelease(
            operation.TenantId,
            operation.Id,
            operation.Body.TargetRevision,
            cancellationToken);
        if (release is null || release.Spec.Config.ConnectionEnvironmentReferences.IsEmpty ||
            await loadWebServiceById(operation.TenantId, operation.Id, cancellationToken) is not { } current)
            return [];
        return [.. WebServiceConnectionTargets.NewlyUsed(current.Spec.Config, release.Spec.Config)];
    }
}
