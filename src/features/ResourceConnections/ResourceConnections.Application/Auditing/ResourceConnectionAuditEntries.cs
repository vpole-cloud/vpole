// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Audit.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Application.Auditing;

/// <summary>What a change of a connection did, with the current names of its source and destination.</summary>
internal sealed class ResourceConnectionAuditEntries(
    LoadResourceRegistrationPlanningSnapshot loadRegistration
)
{
    public async Task<ActorMutation> MutationAsync(
        ResourceConnection connection,
        string actionId,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var resources = new List<RegisteredResource>();
        foreach (var (type, id) in new[]
                 {
                     (connection.SourceResourceTypeId, connection.SourceResourceId),
                     (connection.DestinationResourceTypeId, connection.DestinationResourceId),
                 }.Distinct())
            if (await loadRegistration(
                    new LoadRegisteredResourceRequest(connection.TenantId, ResourceTypeId.Create(type), id),
                    session,
                    cancellationToken) is { } snapshot)
                resources.Add(snapshot.Resource);
        return new ActorMutation(
            connection.TenantId,
            [ResourceConnectionAudit.Entry(connection, actionId, resources)]);
    }
}
