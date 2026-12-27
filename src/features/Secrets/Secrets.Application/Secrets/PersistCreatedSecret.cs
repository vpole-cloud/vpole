// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using Pole.Database;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Secrets;

public delegate Task<PersistCreatedSecretResult> PersistCreatedSecret(
    string tenantId,
    string groupId,
    string scopeId,
    string name,
    string purpose,
    Dictionary<string, string> values,
    AuditActor actor,
    CancellationToken ct);

public union PersistCreatedSecretResult(
    Secret,
    SecretNameAlreadyExists,
    SecretReferenceRejected,
    SecretEncryptionFailed);

internal sealed class MongoPersistCreatedSecret(
    SecretCreation creation,
    MongoRunTransaction transactions,
    EncryptSecretVersion encrypt,
    TimeProvider clock,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public async Task<PersistCreatedSecretResult> InvokeAsync(
        string tenantId,
        string groupId,
        string scopeId,
        string name,
        string purpose,
        Dictionary<string, string> values,
        AuditActor actor,
        CancellationToken ct)
    {
        var secret = SecretFactory.Create(
            ObjectId.GenerateNewId().ToString(),
            SecretIdentity.ObjectId(tenantId),
            SecretIdentity.ObjectId(groupId),
            SecretIdentity.ObjectId(scopeId),
            name,
            purpose,
            values.Keys,
            clock.GetUtcNow().UtcDateTime);
        var encrypted = await encrypt(secret, new SecretValues(values), ct);
        if (encrypted is not SecretVersion version)
            return new SecretEncryptionFailed();

        return await transactions.InvokeOutcomeAsync<PersistCreatedSecretResult>(
            async (tx, token) =>
            {
                switch (await creation.CreateAsync(secret, version, tx.Session, token))
                {
                    case Secret created:
                        await appendAuditRecord(SecretAudit.CreatedRecord(created, actor), tx.Session, token);
                        return tx.Commit(created);
                    case SecretNameAlreadyExists taken:
                        return tx.Abort(taken);
                    default:
                        return tx.Abort(new SecretReferenceRejected());
                }
            },
            ct);
    }
}
