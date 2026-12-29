// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Clusters

open System.Threading
open System.Threading.Tasks
open MongoDB.Driver
open Pole.Features.Outbox.Contracts
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Mongo
open Pole.Features.Postgres.Domain

/// Records the bootstrap Secret of a cluster that Git adopts. This is a step inside the transaction of an adoption, and
/// no user can send it. False when the cluster changed.
type AdoptPostgresCluster =
    delegate of
        cluster: PostgresCluster *
        bootstrap: PostgresBootstrapCredential *
        session: IClientSessionHandle *
        cancellationToken: CancellationToken ->
            Task<bool>

type MongoAdoptPostgresCluster(clusters: IMongoCollection<PostgresCluster>, storeOutboxWrites: StoreOutboxWrites) =
    member _.InvokeAsync(cluster: PostgresCluster, bootstrap, session, cancellationToken: CancellationToken) =
        task {
            PostgresPersistenceGuards.transaction session "PostgreSQL adoption"
            let adopted = cluster.AdoptConfigured(bootstrap)

            let! replaced =
                clusters.ReplaceOneAsync(
                    session,
                    PostgresFilters.atRevision cluster,
                    adopted,
                    cancellationToken = cancellationToken
                )

            if replaced.ModifiedCount <> 1L then
                return false
            else
                do!
                    storeOutboxWrites.Invoke(
                        session,
                        [| OutboxWrite.Create(PostgresClusterEvents.updated cluster adopted) |],
                        cancellationToken
                    )

                return true
        }
