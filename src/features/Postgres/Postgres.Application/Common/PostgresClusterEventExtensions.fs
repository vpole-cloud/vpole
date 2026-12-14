// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Common

open Pole.Features.Events.Abstractions
open Pole.Features.Postgres.Domain
open Pole.Features.Postgres.Events

[<RequireQualifiedAccess>]
module PostgresClusterEvents =
    let private toSnapshotSpec (spec: PostgresClusterSpec) : PostgresClusterSpecSnapshot =
        { Instances = spec.Instances
          Storage = spec.Storage
          StorageProfileId = spec.StorageProfileId
          Version = spec.Version
          ReplicationMode = spec.ReplicationMode.ToString() }

    let created (cluster: PostgresCluster) : PostgresClusterCreatedEvent =
        { EventCore = EventCore.Create(cluster.TenantId)
          ClusterId = cluster.Id
          Name = cluster.Name
          ResourceGroupId = cluster.ResourceGroupId
          ResourceRevision = cluster.Revision
          Spec = toSnapshotSpec cluster.Spec }

    let deleted (cluster: PostgresCluster) : PostgresClusterDeletedEvent =
        { EventCore = EventCore.Create(cluster.TenantId)
          ClusterId = cluster.Id
          Name = cluster.Name
          ResourceGroupId = cluster.ResourceGroupId
          ResourceRevision = cluster.Revision
          Spec = toSnapshotSpec cluster.Spec }

    let updated (previous: PostgresCluster) (next: PostgresCluster) : PostgresClusterUpdatedEvent =
        { EventCore = EventCore.Create(next.TenantId)
          ClusterId = next.Id
          Name = next.Name
          ResourceGroupId = next.ResourceGroupId
          ResourceRevision = next.Revision
          Changes =
            { Spec = UpdateLog<PostgresClusterSpecSnapshot>.Of(toSnapshotSpec previous.Spec, toSnapshotSpec next.Spec) } }
