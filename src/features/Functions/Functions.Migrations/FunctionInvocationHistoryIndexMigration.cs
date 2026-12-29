// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.Functions.Migrations;

/// <summary>
///     Lets the newest invocations of an app be read without loading and sorting all of them. The state is last, so
///     one index serves the whole list and the failed runs of an app that fails often.
/// </summary>
public sealed class FunctionInvocationHistoryIndexMigration : IMigration
{
    public ObjectId Id => new("6b7b0362b213917a38c38001");
    public string Name => "Function invocation history index";
    public string Description => "Creates the index for the newest timer invocations of a Function App.";

    public Task Up(IMongoDatabase context, CancellationToken cancellationToken = default) => context
        .GetCollection<BsonDocument>("FunctionInvocations")
        .Indexes
        .CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys
                    .Ascending("TenantId")
                    .Ascending("FunctionAppId")
                    .Descending("CreatedAtUtc")
                    .Ascending("State"),
                new CreateIndexOptions { Name = "IX_FunctionInvocations_App_CreatedAt_State" }),
            cancellationToken: cancellationToken);
}
