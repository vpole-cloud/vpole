// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Clusters

open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open MongoDB.Driver
open Pole.Features.Core.Multitenancy
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Mongo
open Pole.Features.Postgres.Domain

/// A user-facing page: Scope is the tenant and the groups the caller may list.
type PostgresClusterListQuery =
    { Scope: TenantReadScope
      PageNumber: int
      PageSize: int }

    member this.Skip = (this.PageNumber - 1) * this.PageSize

type PostgresClusterPage =
    { Items: IReadOnlyList<PostgresCluster>
      TotalCount: int64 }

type LoadPostgresClusterPage =
    delegate of query: PostgresClusterListQuery * cancellationToken: CancellationToken -> Task<PostgresClusterPage>

type MongoLoadPostgresClusterPage(clusters: IMongoCollection<PostgresCluster>) =
    member _.InvokeAsync(query: PostgresClusterListQuery, cancellationToken: CancellationToken) =
        task {
            if isNull (box query) then
                nullArg "query"

            PostgresPersistenceGuards.listQuery query.Scope.TenantId query.PageNumber query.PageSize
            let visibleClusters = PostgresFilters.forList query.Scope

            let! totalCount =
                clusters.CountDocumentsAsync(visibleClusters, cancellationToken = cancellationToken)

            // Names are unique per tenant, so the tenant/name index orders every page.
            let! items =
                clusters
                    .Find(visibleClusters)
                    .SortBy(fun cluster -> cluster.Name)
                    .Skip(query.Skip)
                    .Limit(query.PageSize)
                    .ToListAsync(cancellationToken)

            return
                { Items = items :> IReadOnlyList<PostgresCluster>
                  TotalCount = totalCount }
        }
