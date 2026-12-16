// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Search.Migrations

open System.Threading
open MongoDB.Bson
open MongoDB.Driver
open Pole.Migrations

/// Backs read-scoped search: every query is bound to one tenant and filters by type and group. The key-prefix scan
/// stays within the tenant, and the type and group are checked in the index before a document is fetched. The
/// unscoped key indexes served no tenant-bound query and drew the planner into scanning other tenants' keys.
type SearchReadScopeIndexMigration() =
    static member IndexName = "IX_SearchSourceDocuments_Tenant_Key_Type_Group"

    interface IMigration with
        member _.Id = ObjectId("6b750138b213917a38c38138")
        member _.Name = "Search read-scope index"

        member _.Description =
            "Replaces the unscoped search-key indexes with a tenant, key, type and group index for read-scoped search."

        member _.Up(database: IMongoDatabase, cancellationToken: CancellationToken) =
            task {
                let sources = database.GetCollection<BsonDocument>("SearchSourceDocuments")

                let! _ =
                    sources.Indexes.CreateOneAsync(
                        CreateIndexModel<BsonDocument>(
                            Builders<BsonDocument>.IndexKeys
                                .Ascending("TenantId")
                                .Ascending("SearchKeys.Value")
                                .Ascending("ResourceTypeId")
                                .Ascending("ResourceGroupId"),
                            CreateIndexOptions(Name = SearchReadScopeIndexMigration.IndexName)
                        ),
                        cancellationToken = cancellationToken
                    )

                let! existing = sources.Indexes.List(cancellationToken).ToListAsync(cancellationToken)

                for name in
                    [ "IX_SearchSourceDocuments_SearchKeys_Value"
                      "IX_SearchSourceDocuments_SourceApiName_SearchKeys_Value" ] do
                    if existing |> Seq.exists (fun index -> index["name"].AsString = name) then
                        do! sources.Indexes.DropOneAsync(name, cancellationToken)
            }
