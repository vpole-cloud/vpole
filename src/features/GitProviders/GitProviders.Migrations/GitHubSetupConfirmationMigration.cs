// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.GitProviders.Migrations;

public sealed class GitHubSetupConfirmationMigration : IMigration
{
    public ObjectId Id => new("6b2a1a00b213917a38c37901");
    public string Name => "GitHub setup confirmation";
    public string Description => "Indexes the confirmation token of verified GitHub setups.";

    public Task Up(IMongoDatabase context, CancellationToken cancellationToken = default) => context
        .GetCollection<BsonDocument>("GitHubSetupAttempts")
        .Indexes
        .CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("State.ConfirmationTokenHash"),
                new CreateIndexOptions
                {
                    Unique = true,
                    Sparse = true,
                    Name = "UX_GitHubSetupAttempts_Confirmation",
                }),
            cancellationToken: cancellationToken);
}
