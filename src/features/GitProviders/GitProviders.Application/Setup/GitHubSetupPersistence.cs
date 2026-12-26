// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.Mongo;
using Pole.Features.GitProviders.Domain;
using Pole.Features.Outbox.Contracts;

namespace Pole.Features.GitProviders.Application.Setup;

/// <summary>
///     Mongo protocol for one-time GitHub setup attempts. Its operations share the
///     setup-state transition protocol and are intentionally kept together.
/// </summary>
internal sealed class GitHubSetupPersistence(
    IMongoCollection<GitHubSetupAttempt> _attempts,
    IMongoCollection<GitProviderConnection> _connections,
    MongoRunTransaction transactions,
    StoreOutboxWrites outbox,
    AppendTenantAuditRecord appendAuditRecord
)
{
    internal async Task<GitHubSetupAttempt?> FindAwaitingInstallationAsync(
        string stateHash,
        DateTime now,
        CancellationToken cancellationToken) => await _attempts
        .Find(GitProviderFilters.AwaitingGitHubInstallation(stateHash, now))
        .FirstOrDefaultAsync(cancellationToken);

    internal async Task<GitHubSetupAttempt?> PromoteToOAuthAsync(
        string attemptId,
        AwaitingGitHubOAuth oauthSetup,
        CancellationToken cancellationToken) => await _attempts.FindOneAndUpdateAsync(
        GitProviderFilters.AwaitingGitHubInstallationById(attemptId),
        Builders<GitHubSetupAttempt>.Update.Set(item => item.State, oauthSetup),
        new FindOneAndUpdateOptions<GitHubSetupAttempt>
        {
            ReturnDocument = ReturnDocument.After,
        },
        cancellationToken);

    internal async Task<GitHubSetupAttempt?> ConsumeOAuthAsync(
        string stateHash,
        DateTime now,
        CancellationToken cancellationToken) => await _attempts.FindOneAndUpdateAsync(
        GitProviderFilters.AwaitingGitHubOAuth(stateHash, now),
        Builders<GitHubSetupAttempt>.Update.Set(item => item.State, new ConsumedGitHubSetup(now)),
        new FindOneAndUpdateOptions<GitHubSetupAttempt>
        {
            ReturnDocument = ReturnDocument.Before,
        },
        cancellationToken);

    internal async Task<GitHubSetupAttempt?> AwaitUserAsync(
        string attemptId,
        GitHubSetupState awaiting,
        CancellationToken cancellationToken) => await _attempts.FindOneAndUpdateAsync(
        GitProviderFilters.ConsumedGitHubSetupById(attemptId),
        Builders<GitHubSetupAttempt>.Update.Set(item => item.State, awaiting),
        new FindOneAndUpdateOptions<GitHubSetupAttempt>
        {
            ReturnDocument = ReturnDocument.After,
        },
        cancellationToken);

    internal async Task<AwaitingGitHubInstallationChoice?> FindChoiceAsync(
        GitHubSetupReference setup,
        string tokenHash,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var attempt = await _attempts.Find(GitProviderFilters.AwaitingGitHubInstallationChoice(setup, tokenHash, now))
            .FirstOrDefaultAsync(cancellationToken);
        return attempt?.State as AwaitingGitHubInstallationChoice;
    }

    internal async Task<GitHubSetupAttempt?> ConsumeConfirmationAsync(
        ConfirmGitHubSetupRequest request,
        string tokenHash,
        DateTime now,
        CancellationToken cancellationToken) => await _attempts.FindOneAndUpdateAsync(
        GitProviderFilters.AwaitingGitHubConfirmation(request, tokenHash, now),
        Builders<GitHubSetupAttempt>.Update.Set(item => item.State, new ConsumedGitHubSetup(now)),
        new FindOneAndUpdateOptions<GitHubSetupAttempt>
        {
            ReturnDocument = ReturnDocument.Before,
        },
        cancellationToken);

    internal async Task<UpsertGitProviderConnectionOutcome> UpsertConnectionAsync(
        GitProviderConnectionLink link,
        GitHubSetupToSpend? setup,
        CancellationToken cancellationToken)
    {
        try
        {
            return await UpsertAsync(link, setup, cancellationToken);
        }
        catch (MongoWriteException exception) when (MongoDuplicateKey.IsForIndex(
                                                        exception,
                                                        GitProviderConnectionIndexes.TechnicalName,
                                                        _connections.CollectionNamespace.CollectionName))
        {
            // The same installation/name can race on either unique index. Re-read its identity before classifying.
            var existing = await _connections.Find(
                    GitProviderFilters.ConnectionByInstallation(link.Installation.ExternalInstallationId))
                .FirstOrDefaultAsync(cancellationToken);

            if (existing is not null)
                return await UpsertAsync(link, setup, cancellationToken);

            return new GitProviderConnectionNameConflict(link.TechnicalName);
        }
        catch (MongoWriteException exception) when (MongoDuplicateKey.IsForIndex(
                                                        exception,
                                                        GitProviderConnectionIndexes.Installation,
                                                        _connections.CollectionNamespace.CollectionName))
        {
            return await UpsertAsync(link, setup, cancellationToken);
        }
    }

    private async Task<UpsertGitProviderConnectionOutcome> UpsertAsync(
        GitProviderConnectionLink link,
        GitHubSetupToSpend? setup,
        CancellationToken cancellationToken)
    {
        var (installation, actor, now) = (link.Installation, link.Actor, link.Now);
        return await transactions.InvokeOutcomeAsync<UpsertGitProviderConnectionOutcome>(
            async (tx, ct) =>
            {
                if (setup is not null)
                {
                    var spent = await _attempts.UpdateOneAsync(
                        tx.Session,
                        GitProviderFilters.AwaitingGitHubInstallationChoice(setup.Setup, setup.TokenHash, now),
                        Builders<GitHubSetupAttempt>.Update.Set(item => item.State, new ConsumedGitHubSetup(now)),
                        cancellationToken: ct);
                    if (spent.ModifiedCount == 0)
                        return tx.Abort(new GitHubSetupNotFound());
                }

                var globalFilter = GitProviderFilters.ConnectionByInstallation(installation.ExternalInstallationId);
                var existing = await _connections.Find(tx.Session, globalFilter).FirstOrDefaultAsync(ct);
                if (existing is not null)
                {
                    if (!string.Equals(existing.TenantId, link.TenantId, StringComparison.Ordinal))
                        return tx.Abort(new GitProviderConnectionOwnershipRejected());

                    if (!string.Equals(existing.TechnicalName, link.TechnicalName, StringComparison.Ordinal))
                        return tx.Abort(new GitProviderConnectionNameMismatch(existing.TechnicalName));

                    var changed = await _connections.UpdateOneAsync(
                        tx.Session,
                        GitProviderFilters.ConnectionById(existing.Id),
                        Builders<GitProviderConnection>.Update
                            .Set(item => item.AccountId, installation.AccountId)
                            .Set(item => item.AccountLogin, installation.AccountLogin)
                            .Set(item => item.AccountType, installation.AccountType)
                            .Set(item => item.RepositorySelection, installation.RepositorySelection)
                            .Set(item => item.UpdatedAtUtc, now),
                        cancellationToken: ct);
                    if (changed.ModifiedCount == 1)
                    {
                        await outbox(tx.Session, [OutboxWrite.Create(existing.ToChangedEvent())], ct);
                        var relinked = existing with
                        {
                            AccountId = installation.AccountId,
                            AccountLogin = installation.AccountLogin,
                            AccountType = installation.AccountType,
                            RepositorySelection = installation.RepositorySelection,
                        };
                        // Repeating setup without a recorded account change only refreshes the timestamp.
                        var record = GitProviderAudit.ConnectedRecord(existing, relinked, actor);
                        if (record.Changes.Count > 0)
                            await appendAuditRecord(record, tx.Session, ct);
                    }

                    return tx.Commit(new LinkedGitProviderConnection(existing.Id));
                }

                var connection = GitProviderConnectionFactory.Create(
                    link.TenantId,
                    link.TechnicalName,
                    GitProviderKind.GitHub,
                    installation.ExternalInstallationId,
                    installation.AccountId,
                    installation.AccountLogin,
                    installation.AccountType,
                    installation.RepositorySelection,
                    link.UserId,
                    GitProviderConnectionFactory.DefaultOptions with
                    {
                        CreatedAtUtc = now,
                        UpdatedAtUtc = now,
                    });
                await _connections.InsertOneAsync(tx.Session, connection, cancellationToken: ct);

                await outbox(tx.Session, [OutboxWrite.Create(connection.ToChangedEvent())], ct);
                await appendAuditRecord(GitProviderAudit.ConnectedRecord(null, connection, actor), tx.Session, ct);
                return tx.Commit(new LinkedGitProviderConnection(connection.Id));
            },
            cancellationToken);
    }
}

internal sealed record GitProviderConnectionLink(
    string TenantId,
    string UserId,
    string TechnicalName,
    GitHubInstallationMetadata Installation,
    AuditActor Actor,
    DateTime Now
);

/// <summary>A setup that is spent in the transaction that saves its connection, and stays usable otherwise.</summary>
internal sealed record GitHubSetupToSpend(
    GitHubSetupReference Setup,
    string TokenHash
);

public sealed record LinkedGitProviderConnection(
    string Id
);

public sealed record GitProviderConnectionOwnershipRejected;

internal union UpsertGitProviderConnectionOutcome(
    LinkedGitProviderConnection,
    GitHubSetupNotFound,
    GitProviderConnectionOwnershipRejected,
    GitProviderConnectionNameConflict,
    GitProviderConnectionNameMismatch);

public sealed record GitProviderConnectionNameConflict(
    string TechnicalName
);

public sealed record GitProviderConnectionNameMismatch(
    string TechnicalName
);
