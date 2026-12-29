// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Common

open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts
open Pole.Workloads

type PostgresNewPlacement =
    { DeploymentId: string
      /// Null for the default scope of the group.
      IsolationScopeId: string
      Target: ResolvedResourceDeploymentTarget
      Compute: ResourceDeploymentComputeConfiguration
      Storage: ResourceDeploymentStorageConfiguration }

[<RequireQualifiedAccess>]
module PostgresNewPlacements =
    /// Nothing runs for a prepared cluster until it is configured; any other one is reconciled at once.
    let createRequest (cluster: PostgresCluster) (placement: PostgresNewPlacement) =
        if not (cluster.Lifecycle :? ActivePostgresClusterLifecycle) then
            invalidArg "cluster" "A new placement requires an active PostgreSQL cluster."

        if placement.Storage.StorageProfileId <> cluster.Spec.StorageProfileId then
            invalidArg "placement" "The storage profile must match the PostgreSQL configuration."

        if placement.Compute.DeploymentTargetId <> placement.Target.DeploymentTargetId then
            invalidArg "placement" "The compute profile must match the PostgreSQL target."

        CreateResourceDeploymentRequest(
            placement.DeploymentId,
            cluster.TenantId,
            PostgresResourceDeployment.ResourceType,
            cluster.Id,
            cluster.ResourceGroupId,
            placement.IsolationScopeId,
            placement.Target,
            placement.Compute,
            placement.Storage,
            ResourcePlacementCapability.SingleTarget,
            FixedReplicas = cluster.Spec.Instances,
            ResourceRevision = cluster.Revision,
            DeferredActivation = cluster.IsPrepared,
            StorageSizeGb = System.Nullable cluster.Spec.Storage
        )
