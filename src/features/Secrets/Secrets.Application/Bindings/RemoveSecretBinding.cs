// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;

namespace Pole.Features.Secrets.Application.Bindings;

public delegate Task<RemoveSecretBindingResult> RemoveSecretBinding(
    string tenantId,
    string id,
    string bindingId,
    AuditActor actor,
    CancellationToken ct);

public union RemoveSecretBindingResult(
    Secret,
    SecretMissing,
    SecretManagedByProvider,
    SecretGitOwned);

internal sealed class MongoRemoveSecretBinding(
    IMongoCollection<Secret> secrets,
    SecretBindingWrites writes,
    MongoRunTransaction transactions,
    TimeProvider clock,
    IGitOpsMutations git,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public Task<RemoveSecretBindingResult> InvokeAsync(
        string tenantId,
        string id,
        string bindingId,
        AuditActor actor,
        CancellationToken ct)
    {
        bindingId = SecretIdentity.ObjectId(bindingId);
        return transactions.InvokeOutcomeAsync<RemoveSecretBindingResult>(
            async (tx, token) =>
            {
                var current = await secrets.Find(tx.Session, SecretFilters.Identity(tenantId, id))
                    .FirstOrDefaultAsync(token);
                if (current is null)
                    return tx.Abort(new SecretMissing());
                if (!await git.AuthorizeAsync(
                        new AuthorizeGitResourceMutationRequest(tenantId, "SecretBinding", bindingId),
                        tx.Session,
                        token))
                    return tx.Abort(new SecretGitOwned());
                if (current.Management is ProviderManagedSecret owner && owner.BindingId == bindingId)
                    return tx.Abort(new SecretManagedByProvider());
                if (current.Bindings.SingleOrDefault(item => item.Id == bindingId) is not { } binding)
                    return tx.Commit(current);

                var detached = current.Detach(bindingId, clock.GetUtcNow().UtcDateTime);
                await writes.StoreAsync(detached, new SecretBindingRemoved(bindingId), tx.Session, token);
                var consumer = await writes.ConsumerAsync(current, binding, tx.Session, token);
                await appendAuditRecord(
                    SecretAudit.BindingRecord(detached, binding, SecretAudit.Detached, actor, consumer),
                    tx.Session,
                    token);
                return tx.Commit(detached);
            },
            ct);
    }
}
