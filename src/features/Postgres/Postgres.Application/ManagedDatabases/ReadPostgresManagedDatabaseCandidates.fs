// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.ManagedDatabases

open System.Threading
open System.Threading.Tasks
open MongoDB.Driver
open Pole.Features.Core.Multitenancy
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Mongo
open Pole.Features.Postgres.Contracts
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts

/// Candidates the caller can see: synchronous high-availability clusters within the read scope.
type ReadPostgresManagedDatabaseCandidates =
    delegate of scope: TenantReadScope * deploymentTargetId: string * ct: CancellationToken -> Task<PostgresManagedDatabaseCandidate array>

type MongoReadPostgresManagedDatabaseCandidates
    (clusters: IMongoCollection<PostgresCluster>, loadPlacements: LoadResourceDeploymentRuntimePlacements, loadSummaries: LoadResourceDeploymentSets) =
    member _.InvokeAsync(scope: TenantReadScope, deploymentTargetId: string, ct: CancellationToken) =
        task {
            let tenantId = scope.TenantId
            let! found = clusters.Find(PostgresFilters.synchronousHa scope).SortBy(fun item -> item.Name).ToListAsync(ct)
            let! placements = loadPlacements.Invoke(
                LoadResourceDeploymentRuntimePlacementsRequest(tenantId, PostgresResourceDeployment.ResourceType, found |> Seq.map _.Id |> Seq.toArray), ct)
            let! summaries = loadSummaries.Invoke(LoadResourceDeploymentSetsRequest(
                                tenantId, PostgresResourceDeployment.ResourceType, found |> Seq.map _.Id |> Seq.toArray), ct)
            return found |> Seq.choose (fun cluster ->
                let placed = placements |> Seq.filter(fun item -> item.ResourceId = cluster.Id && item.DesiredOperation <> ResourceDeploymentDesiredOperation.Delete && item.Status = ResourceDeploymentStatus.Applied && item.DesiredGeneration > 0L) |> Seq.toArray
                let ready =
                    match summaries.TryGetValue cluster.Id with
                    | true, values when values.Count = 1 ->
                        let summary = values[0]
                        summary.Status = ResourceDeploymentStatus.Applied &&
                        summary.DesiredOperation = ResourceDeploymentDesiredOperation.Apply &&
                        summary.ObservedGeneration = summary.DesiredGeneration &&
                        summary.ResourceRevision = cluster.Revision && summary.FixedReplicas >= 3
                    | _ -> false
                if ready && placed.Length = 1 && placed[0].DeploymentTargetId = deploymentTargetId then
                    Some(PostgresManagedDatabaseCandidate(cluster.Id, cluster.Name, deploymentTargetId, cluster.ResourceGroupId,
                        placed[0].IsolationScopeId, cluster.Spec.Instances, cluster.Spec.ReplicationMode.ToString()))
                else None) |> Seq.toArray
        }
