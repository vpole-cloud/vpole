// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Linq.Expressions;
using MongoDB.Driver;
using Pole.Database;
using Pole.Encryption;
using Pole.Features.Audit.Contracts;
using Pole.Features.DeploymentTargets.Application.Auditing;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Connections;
using Pole.Features.DeploymentTargets.Application.Mongo;
using Pole.Features.DeploymentTargets.Domain;

namespace Pole.Features.DeploymentTargets.Application.Credentials;

public sealed record DeploymentTargetCredentialRewrapSummary(
    long Examined,
    long Rewrapped,
    long ConcurrentChanges
);

public union RewrapDeploymentTargetCredentialsPersistenceOutcome(
    DeploymentTargetCredentialRewrapSummary,
    DeploymentTargetCredentialRewrapConflict);

/// <summary>
///     Rewraps every stored target credential under the active key. After the key check, the request is recorded
///     in its own transaction before the first credential changes; when that record cannot be stored, no
///     credential is rewrapped. The record says the rewrap was requested, not that it completed.
/// </summary>
public delegate Task<RewrapDeploymentTargetCredentialsPersistenceOutcome> RewrapDeploymentTargetCredentials(
    EnvelopeEncryptionKeyReference expectedActiveKey,
    AuditActor actor,
    CancellationToken cancellationToken = default);

internal sealed class MongoRewrapDeploymentTargetCredentials(
    IMongoCollection<DeploymentTarget> deploymentTargets,
    IEnvelopeEncryptionService envelopeEncryption,
    MongoRunTransaction runTransaction,
    AppendPlatformAuditRecord appendAuditRecord
)
{
    private const int BatchSize = 100;

    public async Task<RewrapDeploymentTargetCredentialsPersistenceOutcome> InvokeAsync(
        EnvelopeEncryptionKeyReference expectedActiveKey,
        AuditActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedActiveKey);
        ArgumentNullException.ThrowIfNull(actor);
        if (expectedActiveKey != envelopeEncryption.ActiveKey)
            return new DeploymentTargetCredentialRewrapConflict();

        await runTransaction.InvokeOutcomeAsync<RewrapRequestRecorded>(
            async (transaction, ct) =>
            {
                await appendAuditRecord(
                    DeploymentTargetAudit.CredentialsRewrapRequestedRecord(expectedActiveKey, actor),
                    transaction.Session,
                    ct);
                return transaction.Commit(new RewrapRequestRecorded());
            },
            cancellationToken);

        long examined = 0;
        long rewrapped = 0;
        long concurrentChanges = 0;
        string? cursor = null;
        while (true)
        {
            var filter = DeploymentTargetFilters.AfterId(cursor);
            var batch = await deploymentTargets.Find(filter)
                .SortBy(target => target.Id)
                .Limit(BatchSize)
                .ToListAsync(cancellationToken);
            if (batch.Count == 0)
                break;

            foreach (var target in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                cursor = target.Id;

                EnvelopeRewrapOutcome rewrapResult;
                Expression<Func<DeploymentTarget, EncryptedValue>> encryptedField;
                EncryptedValue currentEnvelope;
                FilterDefinition<DeploymentTarget> casFilter;
                switch (target.Connection)
                {
                    case InClusterDeploymentTargetConnection:
                        continue;
                    case KubeconfigDeploymentTargetConnection kubeconfig:
                        examined++;
                        currentEnvelope = kubeconfig.EncryptedKubeconfig;
                        encryptedField = item =>
                            ((KubeconfigDeploymentTargetConnection)item.Connection).EncryptedKubeconfig;
                        casFilter = DeploymentTargetFilters.AtKubeconfigEnvelope(
                            target.Id,
                            kubeconfig.Version,
                            currentEnvelope);
                        if (ReferencesKey(currentEnvelope, expectedActiveKey))
                            continue;
                        rewrapResult = await envelopeEncryption.RewrapAsync(
                            currentEnvelope,
                            DeploymentTargetConnectionEncryptionContext.ForKubeconfig(target.Id, kubeconfig.Version),
                            cancellationToken);
                        break;
                    case ServiceAccountDeploymentTargetConnection serviceAccount:
                        examined++;
                        currentEnvelope = serviceAccount.EncryptedCredential;
                        encryptedField = item =>
                            ((ServiceAccountDeploymentTargetConnection)item.Connection).EncryptedCredential;
                        casFilter = DeploymentTargetFilters.AtServiceAccountCredentialEnvelope(
                            target.Id,
                            serviceAccount.Version,
                            currentEnvelope);
                        if (ReferencesKey(currentEnvelope, expectedActiveKey))
                            continue;
                        rewrapResult = await envelopeEncryption.RewrapAsync(
                            currentEnvelope,
                            DeploymentTargetConnectionEncryptionContext.ForServiceAccount(
                                target.Id,
                                serviceAccount.Version),
                            cancellationToken);
                        break;
                    default:
                        throw new InvalidOperationException(
                            "A deployment-target credential has an unsupported stored connection kind.");
                }

                if (rewrapResult is not EncryptedValue rewrappedEnvelope)
                    throw new InvalidOperationException(
                        "A deployment-target credential could not be rewrapped by the active encryption provider.");
                if (!ReferencesKey(rewrappedEnvelope, expectedActiveKey))
                    return new DeploymentTargetCredentialRewrapConflict();

                var update = await deploymentTargets.UpdateOneAsync(
                    casFilter,
                    Builders<DeploymentTarget>.Update.Set(encryptedField, rewrappedEnvelope),
                    cancellationToken: cancellationToken);
                if (update.ModifiedCount == 1)
                    rewrapped++;
                else
                    concurrentChanges++;
            }

            if (batch.Count < BatchSize)
                break;
        }

        return new DeploymentTargetCredentialRewrapSummary(examined, rewrapped, concurrentChanges);
    }

    private static bool ReferencesKey(EncryptedValue envelope, EnvelopeEncryptionKeyReference key) =>
        string.Equals(envelope.KeyProviderId, key.ProviderId, StringComparison.Ordinal) &&
        string.Equals(envelope.KeyEncryptionKeyId, key.KeyId, StringComparison.Ordinal) &&
        envelope.KeyEncryptionKeyVersion == key.KeyVersion &&
        string.Equals(envelope.KeyWrapAlgorithm, key.KeyWrapAlgorithm, StringComparison.Ordinal) &&
        envelope.KeyWrapAlgorithmVersion == key.KeyWrapAlgorithmVersion;
}

internal sealed record RewrapRequestRecorded;
