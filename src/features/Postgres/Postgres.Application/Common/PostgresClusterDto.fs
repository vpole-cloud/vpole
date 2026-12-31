// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Common

open System
open Pole.Features.GitOps.Contracts
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts

type PostgresClusterSpecDto =
    { Instances: int
      Storage: int
      StorageProfileId: string
      Version: int
      ReplicationMode: PostgresReplicationMode }

type PostgresClusterDto =
    { Id: string
      Name: string
      ResourceGroupId: string
      Revision: int64
      Lifecycle: string
      DeletionRequestedAtUtc: Nullable<DateTime>
      DeletionDeadlineUtc: Nullable<DateTime>
      Spec: PostgresClusterSpecDto
      Placement: PlacementSummaryDto
      GitOps: GitResourceStatus option }

[<RequireQualifiedAccess>]
module PostgresClusterDto =
    let create
        (cluster: PostgresCluster)
        (placement: PlacementSummaryDto)
        (gitOps: GitResourceStatus)
        : PostgresClusterDto =
        { Id = cluster.Id
          Name = cluster.Name
          ResourceGroupId = cluster.ResourceGroupId
          Revision = cluster.Revision
          Lifecycle =
            match cluster.Lifecycle with
            | :? ActivePostgresClusterLifecycle when cluster.IsPrepared -> "Prepared"
            | :? ActivePostgresClusterLifecycle -> "Active"
            | :? DeletingPostgresClusterLifecycle -> "Deleting"
            | :? PurgingPostgresClusterLifecycle -> "Purging"
            | lifecycle -> invalidOp $"Unsupported PostgreSQL lifecycle '{lifecycle.GetType().Name}'."
          DeletionRequestedAtUtc =
            match cluster.Lifecycle with
            | :? DeletingPostgresClusterLifecycle as deleting -> Nullable deleting.RequestedAtUtc
            | :? PurgingPostgresClusterLifecycle as purging -> Nullable purging.RequestedAtUtc
            | _ -> Nullable()
          DeletionDeadlineUtc =
            match cluster.Lifecycle with
            | :? DeletingPostgresClusterLifecycle as deleting -> Nullable deleting.DeletionDeadlineUtc
            | :? PurgingPostgresClusterLifecycle as purging -> Nullable purging.DeletionDeadlineUtc
            | _ -> Nullable()
          Spec =
            { Instances = cluster.Spec.Instances
              Storage = cluster.Spec.Storage
              StorageProfileId = cluster.Spec.StorageProfileId
              Version = cluster.Spec.Version
              ReplicationMode = cluster.Spec.ReplicationMode }
          Placement = placement
          GitOps = Option.ofObj gitOps }
