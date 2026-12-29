// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Clusters

open System.Threading
open System.Threading.Tasks
open MongoDB.Driver
open Pole.Actors
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Mongo
open Pole.Features.Postgres.Domain

type LoadPostgresClusterByName =
    delegate of tenantId: string * name: string * cancellationToken: CancellationToken -> Task<PostgresCluster option>

type MongoLoadPostgresClusterByName(clusters: IMongoCollection<PostgresCluster>) =
    member _.InvokeAsync(tenantId, name, cancellationToken: CancellationToken) =
        task {
            let! cluster = clusters.Find(PostgresFilters.byName tenantId name).FirstOrDefaultAsync(cancellationToken)
            return if isNull (box cluster) then None else Some cluster
        }

/// Reads a cluster again in the transaction that changes it: None when it changed since the first read.
type ReloadPostgresCluster =
    delegate of
        read: PostgresCluster * session: IClientSessionHandle * cancellationToken: CancellationToken ->
            Task<PostgresCluster option>

type MongoReloadPostgresCluster(clusters: IMongoCollection<PostgresCluster>, actors: IActorContext) =
    member _.InvokeAsync(read: PostgresCluster, session: IClientSessionHandle, cancellationToken: CancellationToken) =
        task {
            PostgresPersistenceGuards.transaction session "A repeated PostgreSQL read"

            // Git moves the planning fence in this same transaction, before its command reads the cluster.
            let filter =
                match actors.Current with
                | :? AutomationActor -> PostgresFilters.atBusinessRevision read
                | _ -> PostgresFilters.atRevision read

            let! cluster = clusters.Find(session, filter).FirstOrDefaultAsync(cancellationToken)
            return if isNull (box cluster) then None else Some cluster
        }
