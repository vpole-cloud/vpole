// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;
using Pole.ResultType;

namespace Pole.Features.Secrets.Application.Secrets;

public delegate Task<DeleteStoredSecretResult> DeleteStoredSecret(
    string tenantId,
    string id,
    AuditActor actor,
    CancellationToken ct);

public union DeleteStoredSecretResult(
    Unit,
    SecretMissing,
    SecretBindingsRemain,
    SecretReferenceRejected,
    SecretGitOwned);

internal sealed class MongoDeleteStoredSecret(
    IMongoCollection<Secret> secrets,
    SecretDeletion deletion,
    MongoRunTransaction transactions,
    IGitOpsMutations git,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public Task<DeleteStoredSecretResult> InvokeAsync(
        string tenantId,
        string id,
        AuditActor actor,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<DeleteStoredSecretResult>(
        async (tx, token) =>
        {
            var current = await secrets.Find(tx.Session, SecretFilters.Identity(tenantId, id))
                .FirstOrDefaultAsync(token);
            if (current is null)
                return tx.Abort(new SecretMissing());
            if (!await git.AuthorizeAsync(
                    new AuthorizeGitResourceMutationRequest(tenantId, "Secret", id),
                    tx.Session,
                    token))
                return tx.Abort(new SecretGitOwned());
            if (current is { Bindings.Length: 0, Management: ProviderManagedSecret })
                return tx.Abort(new SecretReferenceRejected());

            switch (await deletion.DeleteAsync(current, tx.Session, token))
            {
                case StoredSecretDeleted:
                    await appendAuditRecord(SecretAudit.DeletedRecord(current, actor), tx.Session, token);
                    return tx.Commit(Unit.Value);
                case SecretBindingsRemain remain:
                    return tx.Abort(remain);
                default:
                    return tx.Abort(new SecretReferenceRejected());
            }
        },
        ct);
}
