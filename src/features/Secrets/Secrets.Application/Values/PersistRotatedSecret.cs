// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Values;

public delegate Task<PersistRotatedSecretResult> PersistRotatedSecret(
    string tenantId,
    string id,
    long expectedVersion,
    Dictionary<string, string> values,
    AuditActor actor,
    CancellationToken ct);

public union PersistRotatedSecretResult(
    Secret,
    SecretMissing,
    SecretVersionConflict,
    SecretMappedKeysRequired,
    SecretEncryptionFailed,
    SecretManagedByProvider);

internal sealed class MongoPersistRotatedSecret(
    IMongoCollection<Secret> secrets,
    SecretRotation rotation,
    MongoRunTransaction transactions,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public Task<PersistRotatedSecretResult> InvokeAsync(
        string tenantId,
        string id,
        long expectedVersion,
        Dictionary<string, string> values,
        AuditActor actor,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<PersistRotatedSecretResult>(
        async (tx, token) =>
        {
            var current = await secrets.Find(tx.Session, SecretFilters.Identity(tenantId, id))
                .FirstOrDefaultAsync(token);
            if (current is null)
                return tx.Abort(new SecretMissing());
            if (current.Management is ProviderManagedSecret)
                return tx.Abort(new SecretManagedByProvider());
            if (current.CurrentVersion != expectedVersion)
                return tx.Abort(new SecretVersionConflict());

            var stored = await rotation.StoreAsync(current, new SecretValues(values), tx.Session, token);
            if (stored is not Secret rotated)
                return tx.Abort(
                    stored is SecretEncryptionFailed failed ? failed :
                    stored is SecretManagedByProvider managed ? managed : new SecretMappedKeysRequired());

            await appendAuditRecord(SecretAudit.RotatedRecord(current, rotated, actor), tx.Session, token);
            return tx.Commit(rotated);
        },
        ct);
}
