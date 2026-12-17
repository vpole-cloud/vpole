// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.Backups.Migrations;

/// <summary>
///     Serves operation history pages for callers who see only some groups. Each selected group is read in creation
///     order and the groups are merged, so a page fetches only the operations it returns. Callers who see every group
///     keep using <c>IX_BackupOperations_Tenant_Created</c>.
/// </summary>
public sealed class BackupOperationReadScopeIndexMigration : IMigration
{
    public const string IndexName = "IX_BackupOperations_Tenant_Group_Created";

    public ObjectId Id => new("6b760139b213917a38c38002");
    public string Name => "Backup operation read-scope history index";

    public string Description =>
        "Back resource-group scoped operation history pages ordered by creation time.";

    public Task Up(IMongoDatabase context, CancellationToken cancellationToken = default) => context
        .GetCollection<BsonDocument>("BackupOperations")
        .Indexes
        .CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys
                    .Ascending("TenantId")
                    .Ascending("ResourceGroupId")
                    .Descending("CreatedAt")
                    .Descending("_id"),
                new CreateIndexOptions { Name = IndexName }),
            cancellationToken: cancellationToken);
}
