// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceConnections.Application.Kubernetes;
using Pole.Features.ResourceConnections.Domain;

namespace Pole.Features.ResourceConnections.Application.Endpoints;

public sealed record ResourceConnectionTargetDto(
    string Phase,
    string Status,
    string Host,
    int Port,
    string? FailureCode
);

public sealed record ResourceConnectionDto(
    string Id,
    string Name,
    string SourceResourceType,
    string SourceResourceId,
    string SourceResourceGroupId,
    string DestinationResourceType,
    string DestinationResourceId,
    string DestinationResourceGroupId,
    string EndpointId,
    string Status,
    long Generation,
    IReadOnlyList<ResourceConnectionTargetDto> Targets,
    ResourceConnectionSuspensionDto? Suspension,
    GitResourceStatus? GitOps
);

/// <summary>
///     Why a connection is suspended. A date says that the resource at this end is deleted and until when it can be
///     restored. "Erase now" ends that time earlier; the connection is deleted when the erasure starts.
/// </summary>
public sealed record ResourceConnectionSuspensionDto(
    DateTime? SourceRestorableUntilUtc,
    DateTime? DestinationRestorableUntilUtc
);

internal static class ResourceConnectionDtoMapping
{
    public static ResourceConnectionDto ToDto(this ResourceConnection connection)
    {
        var targets = connection.Lifecycle switch
        {
            ActiveResourceConnection active => active.RetiringTargets
                .Select(ToCleanupDto)
                .Prepend(
                    ToTargetDto(
                        active.Target.Snapshot,
                        "Apply",
                        active.Target.Status switch
                        {
                            PendingConnectionApply => ("Pending", null),
                            AppliedConnectionApply => ("Applied", null),
                            FailedConnectionApply failed => ("Failed", failed.Reason),
                        }))
                .ToArray(),
            SuspendedResourceConnection suspended => suspended.Targets.Select(ToCleanupDto).ToArray(),
            DeletingResourceConnection deleting => deleting.Targets.Select(ToCleanupDto).ToArray(),
        };
        var status = connection.Lifecycle switch
        {
            DeletingResourceConnection => "Deleting",
            SuspendedResourceConnection => "Suspended",
            ActiveResourceConnection { Target.Status: AppliedConnectionApply } active when
                active.RetiringTargets.All(target => target.Status is CompletedConnectionCleanup) => "Applied",
            ActiveResourceConnection active when active.Target.Status is FailedConnectionApply ||
                active.RetiringTargets.Any(target => target.Status is FailedConnectionCleanup) => "Failed",
            ActiveResourceConnection => "Pending",
        };
        return new ResourceConnectionDto(
            connection.Id,
            connection.Name,
            connection.SourceResourceTypeId,
            connection.SourceResourceId,
            connection.SourceResourceGroupId,
            connection.DestinationResourceTypeId,
            connection.DestinationResourceId,
            connection.DestinationResourceGroupId,
            connection.EndpointId,
            status,
            connection.Generation,
            targets,
            connection.Suspension(),
            null);
    }

    public static ResourceConnectionSuspensionDto? Suspension(this ResourceConnection connection) =>
        connection.Lifecycle is SuspendedResourceConnection suspended
            ? new ResourceConnectionSuspensionDto(
                suspended.SourceRestorableUntilUtc,
                suspended.DestinationRestorableUntilUtc)
            : null;

    private static ResourceConnectionTargetDto ToCleanupDto(CleanupConnectionTarget target) => ToTargetDto(
        target.Snapshot,
        "Cleanup",
        target.Status switch
        {
            PendingConnectionCleanup => ("Pending", null),
            CompletedConnectionCleanup => ("Completed", null),
            FailedConnectionCleanup failed => ("Failed", failed.Reason),
        });

    private static ResourceConnectionTargetDto ToTargetDto(
        ConnectionTargetSnapshot snapshot,
        string phase,
        (string Status, string? FailureCode) outcome) => new(
        phase,
        outcome.Status,
        ResourceConnectionServiceDns.Build(snapshot.DestinationServiceName, snapshot.DestinationNamespace),
        snapshot.DestinationServicePort,
        outcome.FailureCode);
}
