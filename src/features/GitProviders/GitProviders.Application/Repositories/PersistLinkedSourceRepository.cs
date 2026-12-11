// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.Mongo;
using Pole.Features.GitProviders.Domain;
using Pole.Features.Outbox.Contracts;

namespace Pole.Features.GitProviders.Application.Repositories;

public union PersistLinkedSourceRepositoryOutcome(
    SourceRepository,
    SourceRepositoryAlreadyLinked,
    SourceRepositoryNameConflict,
    GitProviderConnectionNotFound);

public delegate Task<PersistLinkedSourceRepositoryOutcome> PersistLinkedSourceRepository(
    SourceRepository repository,
    AuditActor actor,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistLinkedSourceRepository(
    IMongoCollection<SourceRepository> repositories,
    IMongoCollection<GitProviderConnection> connections,
    MongoRunTransaction transactions,
    StoreOutboxWrites outbox,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public Task<PersistLinkedSourceRepositoryOutcome> InvokeAsync(
        SourceRepository repository,
        AuditActor actor,
        CancellationToken cancellationToken = default) =>
        transactions.InvokeOutcomeAsync<PersistLinkedSourceRepositoryOutcome>(
            async (tx, ct) =>
            {
                var result = await CreateAsync(repository, actor, tx.Session, ct);
                return result is SourceRepository ? tx.Commit(result) : tx.Abort(result);
            },
            cancellationToken);

    public async Task<PersistLinkedSourceRepositoryOutcome> CreateAsync(
        SourceRepository repository,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var fenced = await connections.UpdateOneAsync(
            session,
            GitProviderFilters.ConnectionByTenantAndId(repository.TenantId, repository.ConnectionId),
            Builders<GitProviderConnection>.Update.Inc(item => item.ReferenceFence, 1),
            cancellationToken: cancellationToken);
        if (fenced.MatchedCount == 0)
            return new GitProviderConnectionNotFound(repository.ConnectionId);

        try
        {
            await repositories.InsertOneAsync(session, repository, cancellationToken: cancellationToken);
        }
        catch (MongoWriteException exception) when (MongoDuplicateKey.IsForIndex(
                                                        exception,
                                                        SourceRepositoryIndexes.TechnicalName,
                                                        repositories.CollectionNamespace.CollectionName))
        {
            return new SourceRepositoryNameConflict(repository.TechnicalName);
        }
        catch (MongoWriteException exception) when (MongoDuplicateKey.IsForIndex(
                                                        exception,
                                                        SourceRepositoryIndexes.Location,
                                                        repositories.CollectionNamespace.CollectionName))
        {
            return new SourceRepositoryAlreadyLinked(
                repository.ConnectionId,
                repository.ExternalRepositoryId,
                repository.Branch);
        }

        await outbox(session, [OutboxWrite.Create(repository.ToChangedEvent())], cancellationToken);
        await appendAuditRecord(GitProviderAudit.RepositoryLinkedRecord(repository, actor), session, cancellationToken);
        return repository;
    }
}
