// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitProviders.Application.Setup;
using Pole.Features.GitProviders.Domain;

namespace Pole.Tests.Integration.GitProviders;

internal static class GitHubSetupPersistenceExtensions
{
    /// <summary>Saves a connection with a new setup of its tenant and user, which every connection spends.</summary>
    internal static async Task<UpsertGitProviderConnectionOutcome> ConnectAsync(
        this GitHubSetupPersistence persistence,
        IMongoCollection<GitHubSetupAttempt> attempts,
        GitProviderConnectionLink link)
    {
        var tokenHash = ObjectId.GenerateNewId().ToString();
        await attempts.InsertOneAsync(
            GitHubSetupAttemptFactory.Create(
                link.TenantId,
                link.UserId,
                new AwaitingGitHubInstallationChoice(tokenHash, [], HasMore: false),
                new GitHubSetupAttemptFactory.CreateOptions(
                    ObjectId.GenerateNewId().ToString(),
                    link.Now,
                    DateTime.UtcNow.AddMinutes(10))));
        return await persistence.UpsertConnectionAsync(
            link,
            new GitHubSetupToSpend(new GitHubSetupReference(link.TenantId, link.UserId, "unused"), tokenHash),
            CancellationToken.None);
    }
}
