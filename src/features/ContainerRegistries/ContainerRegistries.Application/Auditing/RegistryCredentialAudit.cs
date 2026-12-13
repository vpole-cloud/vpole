// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Pole.ASP.Helpers;
using Pole.Encryption;
using Pole.Features.Audit.Contracts;

namespace Pole.Features.ContainerRegistries.Application.Auditing;

/// <summary>
///     Platform audit actions of registry credentials. A rewrap is recorded by the requested key only: the record
///     is written before the first credential is rewrapped and means the rewrap was requested, not that it
///     completed. Credential secrets are never recorded.
/// </summary>
internal static class RegistryCredentialAudit
{
    public const string Namespace = "pole/registry-credential";
    public const string RewrapRequested = Namespace + ".rewrap-requested";

    private const string KeySubjectType = "pole/encryption-key";

    public static PlatformAuditActions Actions { get; } = new(
        Namespace,
        [
            new PlatformAuditAction(
                RewrapRequested,
                ["providerId", "keyId", "keyVersion", "keyWrapAlgorithm", "keyWrapAlgorithmVersion"]),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AppendPlatformAuditRecordRequest RewrapRequestedRecord(
        EnvelopeEncryptionKeyReference key,
        AuditActor actor) => new(
        RewrapRequested,
        actor,
        [new AuditSubject(KeySubjectType, key.KeyId, $"{key.ProviderId}/{key.KeyId} v{key.KeyVersion}", null)],
        [
            AuditChange.WithValues("providerId", null, key.ProviderId),
            AuditChange.WithValues("keyId", null, key.KeyId),
            AuditChange.WithValues("keyVersion", null, key.KeyVersion.ToString(CultureInfo.InvariantCulture)),
            AuditChange.WithValues("keyWrapAlgorithm", null, key.KeyWrapAlgorithm),
            AuditChange.WithValues(
                "keyWrapAlgorithmVersion",
                null,
                key.KeyWrapAlgorithmVersion.ToString(CultureInfo.InvariantCulture)),
        ]);
}
