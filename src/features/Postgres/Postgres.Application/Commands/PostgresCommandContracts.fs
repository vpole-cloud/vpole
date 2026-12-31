// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Commands

open System.Collections.Immutable
open System.Threading
open System.Threading.Tasks
open Pole.Actors
open Pole.Features.Audit.Contracts
open Pole.Features.ComputeProfiles.Contracts
open Pole.Features.Core.Multitenancy
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Application.Creation
open Pole.Features.Postgres.Application.ManagedDatabases
open Pole.Features.Postgres.Domain
open Pole.Features.Quotas.Contracts
open Pole.Features.ResourceConnections.Contracts
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.Secrets.Contracts
open Pole.Features.StorageProfiles.Contracts

type PostgresSaved =
    { ClusterId: string
      Placement: PlacementSummaryDto
      /// Only a restore has them.
      LostConnections: LostResourceConnections option }

/// What a command refers to by name.
[<RequireQualifiedAccess>]
type PostgresReference =
    | IsolationScope
    | ComputeProfile
    | StorageProfile

/// Why a command changed nothing. Every entry point turns these into its own answer.
[<RequireQualifiedAccess>]
type PostgresCommandError =
    | NameNotFound of name: string
    | RevisionChanged of clusterId: string
    /// Git owns the cluster, a managed database needs it, a Secret binding is in the way, or it changed meanwhile.
    | Conflict of clusterId: string * reason: PostgresMutationConflictReason
    /// Other resources keep their data in the cluster, also deleted ones that can still be restored.
    | KeptByManagedDatabases of clusterId: string * owners: PostgresManagedDatabaseOwners
    | ClusterDeleting of clusterId: string
    | SynchronousHaRequired of clusterId: string
    | StorageShrinkUnsupported of clusterId: string
    | ComputeRuntimeClassUnsupported
    | ReferenceUnavailable of reference: PostgresReference * name: string
    | Compute of ComputeProfileResolutionError
    | Storage of StorageProfileResolutionError
    | Creation of CreatePostgresClusterError
    | Placement of ResourceDeploymentMutationError
    | Quota of QuotaExecutionError
    | BootstrapSecretUnavailable of ConsumerSecretReferenceError
    | BootstrapSecretChanged
    | BootstrapProtectionUnavailable
    | BootstrapValuesTooLarge
    | ConnectionsNotConfirmed of clusterId: string
    | DeletionPlacementMissing of clusterId: string
    | RestoreUnavailable of clusterId: string
    | EraseUnavailable of clusterId: string
    | Declined of ActorDeclined

type PostgresCommandOutcome =
    | PostgresCommandSaved of PostgresSaved
    | PostgresCommandRefused of PostgresCommandError

/// The reconciler moves a placement too, so only that conflict is repeated, with every check.
[<RequireQualifiedAccess>]
module internal PostgresPlacementRetry =
    let run (attempt: CancellationToken -> Task<PostgresCommandOutcome>) ct =
        ResourceDeploymentRevisionRetry.RunAsync(
            attempt,
            (fun outcome ->
                match outcome with
                | PostgresCommandRefused(PostgresCommandError.Placement error) ->
                    error.Value :? ResourceDeploymentChanged
                | _ -> false),
            ct
        )

[<RequireQualifiedAccess>]
module internal PostgresCommandChanges =
    let isStale (expected: ImmutableHashSet<ResourceVersion> option) (cluster: PostgresCluster) =
        expected
        |> Option.exists (fun versions -> not (versions.Contains(ResourceVersion(cluster.Id, cluster.Revision))))

    /// The cluster changed between the first read and the transaction.
    let refusal (expected: ImmutableHashSet<ResourceVersion> option) clusterId =
        if expected.IsSome then
            PostgresCommandError.RevisionChanged clusterId
        else
            PostgresCommandError.Conflict(clusterId, PostgresMutationConflictReason.ExpectedRevisionConflict)
