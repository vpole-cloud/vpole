// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.Mongo;
using Pole.Features.GitProviders.Domain;
using Pole.Features.Outbox.Contracts;

namespace Pole.Features.GitProviders.Application.Connections;

public sealed record GitProviderConnectionDeleted;

public union PersistDeletedGitProviderConnectionOutcome(
    GitProviderConnectionDeleted,
    GitProviderConnectionNotFound,
    GitProviderConnectionHasSourceRepositories,
    GitProviderConnectionHasGitOpsSources);

public delegate Task<PersistDeletedGitProviderConnectionOutcome> DeleteGitProviderConnection(
    string tenantId,
    string connectionId,
    AuditActor actor,
    CancellationToken cancellationToken = default);

internal sealed class MongoDeleteGitProviderConnection(
    IMongoCollection<GitProviderConnection> gitProviderConnections,
    IMongoCollection<SourceRepository> sourceRepositories,
    EnsureNoGitSourceUsesConnection ensureNoGitSource,
    MongoRunTransaction transactions,
    StoreOutboxWrites outbox,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public async Task<PersistDeletedGitProviderConnectionOutcome> InvokeAsync(
        string tenantId,
        string connectionId,
        AuditActor actor,
        CancellationToken cancellationToken = default)
    {
        var connections = gitProviderConnections;
        var connectionFilter = GitProviderFilters.ConnectionByTenantAndId(tenantId, connectionId);
        return await transactions.InvokeOutcomeAsync<PersistDeletedGitProviderConnectionOutcome>(
            async (tx, ct) =>
            {
                var current = await connections.Find(tx.Session, connectionFilter).FirstOrDefaultAsync(ct);
                if (current is null)
                    return tx.Abort(new GitProviderConnectionNotFound(connectionId));

                var repositories = sourceRepositories;
                if (await repositories.Find(
                            tx.Session,
                            GitProviderFilters.SourceRepositoriesByTenantAndConnection(tenantId, connectionId))
                        .AnyAsync(ct))
                    return tx.Abort(new GitProviderConnectionHasSourceRepositories(connectionId));

                if (await ensureNoGitSource(
                        new GitConnectionUseRequest(current.TenantId, current.Provider.ToString(), current.Id),
                        tx.Session,
                        ct) is GitSourcesUseConnection used)
                    return tx.Abort(new GitProviderConnectionHasGitOpsSources(connectionId, used.Known));

                var deleted = await connections.FindOneAndDeleteAsync(
                    tx.Session,
                    connectionFilter,
                    cancellationToken: ct);
                if (deleted is null)
                    return tx.Abort(new GitProviderConnectionNotFound(connectionId));
                await outbox(tx.Session, [OutboxWrite.Create(deleted.ToChangedEvent())], ct);
                await appendAuditRecord(GitProviderAudit.ConnectionDeletedRecord(deleted, actor), tx.Session, ct);
                return tx.Commit(new GitProviderConnectionDeleted());
            },
            cancellationToken);
    }
}
