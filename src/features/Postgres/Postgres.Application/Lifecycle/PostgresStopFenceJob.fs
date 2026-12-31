// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Lifecycle

open System
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open MongoDB.Driver
open k8s
open k8s.Autorest
open Pole.Features.Core.Kubernetes
open Pole.Features.DeploymentTargets.Contracts
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Kubernetes
open Pole.Features.Postgres.Application.Mongo
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts

/// Ends the open sessions of deleted clusters that cannot stop yet; see PostgresStopFence. The reconciler does not come
/// back after it has asked for the stop, so this job sets the fence and lifts it.
type PostgresStopFenceJob
    (
        clusters: IMongoCollection<PostgresCluster>,
        loadPlacements: LoadResourceDeploymentRuntimePlacements,
        clients: IKubernetesClientProvider,
        clock: TimeProvider,
        logger: ILogger<PostgresStopFenceJob>
    ) =
    let pageSize = 100
    let limit = TimeSpan.FromSeconds 15.0

    let stopsOf (page: PostgresCluster seq) ct =
        task {
            let stops = ResizeArray()

            for tenant in page |> Seq.groupBy _.TenantId do
                let! placements =
                    loadPlacements.Invoke(
                        LoadResourceDeploymentRuntimePlacementsRequest(
                            fst tenant,
                            PostgresResourceDeployment.ResourceType,
                            snd tenant |> Seq.map _.Id |> Seq.toArray
                        ),
                        ct
                    )

                for placement in placements do
                    stops.Add(
                        struct (placement.DeploymentTargetId,
                                { ClusterId = placement.ResourceId
                                  NamespaceName = placement.KubernetesNamespace
                                  DeploymentId = placement.DeploymentId
                                  Generation = placement.DesiredGeneration })
                    )

            return stops
        }

    /// False when the target did not answer. Its other clusters then wait for the next pass.
    let advance (client: IKubernetes) (stop: PostgresClusterStop) (ct: CancellationToken) =
        task {
            use timeout = CancellationTokenSource.CreateLinkedTokenSource ct
            timeout.CancelAfter limit

            try
                match! PostgresStopFence.advance client stop (clock.GetUtcNow()) 1 timeout.Token with
                | PostgresFenceOutcome.Unchanged -> ()
                | outcome ->
                    logger.LogInformation(
                        "Deleted PostgreSQL {ClusterId} waits for its stop, and its fence changed: {Outcome}",
                        stop.ClusterId,
                        string outcome
                    )

                return true
            with error when not ct.IsCancellationRequested ->
                logger.LogWarning(error, "The fence of deleted PostgreSQL {ClusterId} was not checked", stop.ClusterId)
                // Any answer, and any other error, can be about this one cluster, and it would come back in each pass.
                return error :? HttpOperationException || not (KubernetesAnswer.IsMissing error)
        }

    let advanceTarget (targetId: string) (stops: PostgresClusterStop seq) (ct: CancellationToken) : Task =
        task {
            try
                let! client = clients.GetAsync(targetId, ct)
                use remaining = stops.GetEnumerator()
                let mutable answers = true

                while answers && remaining.MoveNext() do
                    let! answered = advance client remaining.Current ct
                    answers <- answered
            with :? DeploymentTargetUnavailableException as error ->
                logger.LogInformation(
                    "Deleted PostgreSQL clusters of target {DeploymentTargetId} are not checked: {Reason}",
                    targetId,
                    error.Reason
                )
        }

    member _.ProcessAsync(ct: CancellationToken) : Task =
        task {
            let stops = ResizeArray()
            let mutable after = None
            let mutable more = true

            // Background discovery intentionally spans tenants; the placements are read with the persisted tenant.
            while more do
                let! page =
                    clusters
                        .Find(PostgresFilters.deleting after)
                        .SortBy(fun cluster -> cluster.Id)
                        .Limit(pageSize)
                        .ToListAsync(ct)

                let! found = stopsOf page ct
                stops.AddRange found
                more <- page.Count = pageSize

                if page.Count > 0 then
                    after <- Some page[page.Count - 1].Id

            // Targets do not wait for each other, because one that does not answer would keep the fences of the others.
            do!
                stops
                |> Seq.groupBy (fun struct (target, _) -> target)
                |> Seq.map (fun (target, found) ->
                    advanceTarget target (found |> Seq.map (fun struct (_, stop) -> stop)) ct)
                |> Seq.toArray
                |> Task.WhenAll
        }
