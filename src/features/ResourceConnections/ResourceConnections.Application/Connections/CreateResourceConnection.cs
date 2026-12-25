// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceConnections.Application.Auditing;
using Pole.Features.ResourceConnections.Application.Mongo;
using Pole.Features.ResourceConnections.Application.Topology;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceConnections.Events;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Application.Connections;

/// <summary>What a new connection joins, with the IDs of both resources.</summary>
public sealed record ResourceConnectionDefinition(
    string TenantId,
    string Name,
    ResourceTypeId SourceResourceType,
    string SourceResourceId,
    ResourceTypeId DestinationResourceType,
    string DestinationResourceId,
    string EndpointId
);

public sealed record ConnectionResourceMissing;

public sealed record ConnectionSourceUnsupported;

public sealed record ConnectionEndpointUnsupported;

public sealed record ConnectionSourceHasNoPlacements;

public sealed record ConnectionPlacementDeleting;

public sealed record ConnectionDestinationTargetMissing(
    string TargetId
);

public sealed record ConnectionDestinationTargetAmbiguous(
    string TargetId
);

public sealed record ConnectionNameAlreadyExists(
    string Name
);

public union CreateResourceConnectionPersistenceOutcome(
    ResourceConnection,
    ConnectionResourceMissing,
    ConnectionEndpointUnsupported,
    ConnectionSourceHasNoPlacements,
    ConnectionPlacementDeleting,
    ConnectionDestinationTargetMissing,
    ConnectionDestinationTargetAmbiguous,
    ConnectionNameAlreadyExists);

internal sealed class MongoCreateResourceConnection(
    FenceRegisteredResource fenceRegistration,
    ResourceConnectionTopologyAdmission admission,
    IMongoCollection<ResourceConnection> connections,
    StoreOutboxWrites storeOutboxWrites
)
{
    /// <summary>Writes the connection and its event. The caller records the audit entry in the same transaction.</summary>
    public async Task<CreateResourceConnectionPersistenceOutcome> CreateAsync(
        string connectionId,
        ResourceConnectionDefinition definition,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("Connection creation requires an active transaction.");

        var references = new[]
            {
                new FenceRegisteredResourceRequest(
                    definition.TenantId,
                    definition.SourceResourceType,
                    definition.SourceResourceId),
                new FenceRegisteredResourceRequest(
                    definition.TenantId,
                    definition.DestinationResourceType,
                    definition.DestinationResourceId),
            }.Distinct()
            .OrderBy(item => item.ResourceTypeId.Value, StringComparer.Ordinal)
            .ThenBy(item => item.ResourceId, StringComparer.Ordinal);
        var resources = new List<RegisteredResource>();
        foreach (var reference in references)
        {
            if (await fenceRegistration(reference, session, cancellationToken) is not { } resource)
                return new ConnectionResourceMissing();
            resources.Add(resource);
        }

        var admitted = await admission.ReadAsync(definition, session, cancellationToken);
        return admitted switch
        {
            ResolvedResourceConnectionTopology topology => await PersistAsync(topology),
            ConnectionResourceMissing error => error,
            ConnectionEndpointUnsupported error => error,
            ConnectionSourceHasNoPlacements error => error,
            ConnectionPlacementDeleting error => error,
            ConnectionDestinationTargetMissing error => error,
            ConnectionDestinationTargetAmbiguous error => error,
        };

        async Task<CreateResourceConnectionPersistenceOutcome> PersistAsync(ResolvedResourceConnectionTopology topology)
        {
            // Both groups come from the registrations fenced above. They equal the groups the pipeline authorized through
            // the owners' locators, because a resource's group never changes, and the connection keeps them.
            var connection = ResourceConnectionFactory.Create(
                connectionId,
                definition.TenantId,
                definition.Name,
                definition.SourceResourceType,
                definition.SourceResourceId,
                GroupOf(definition.SourceResourceType, definition.SourceResourceId),
                definition.DestinationResourceType,
                definition.DestinationResourceId,
                GroupOf(definition.DestinationResourceType, definition.DestinationResourceId),
                definition.EndpointId,
                topology.Targets);
            try
            {
                await connections.InsertOneAsync(session, connection, cancellationToken: cancellationToken);
            }
            catch (MongoWriteException exception) when (MongoDuplicateKey.IsForIndex(
                                                            exception,
                                                            ResourceConnectionIndexes.TenantName,
                                                            connections.CollectionNamespace.CollectionName))
            {
                return new ConnectionNameAlreadyExists(definition.Name);
            }

            await storeOutboxWrites(
                session,
                [
                    OutboxWrite.Create(
                        new ResourceConnectionCreatedEvent(
                            connection.Id,
                            connection.Generation,
                            connection.SourceResourceGroupId,
                            connection.DestinationResourceGroupId)
                            { EventCore = EventCore.Create(definition.TenantId) }),
                ],
                cancellationToken);
            return connection;
        }

        // The fenced registration of a resource the request names; its group is the one authorized for the request.
        string GroupOf(ResourceTypeId type, string id) => resources
            .Single(resource => resource.ResourceTypeId.Value == type.Value && resource.ResourceId == id)
            .ResourceGroupId;
    }
}
