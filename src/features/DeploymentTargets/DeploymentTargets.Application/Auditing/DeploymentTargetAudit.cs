// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Pole.ASP.Helpers;
using Pole.Encryption;
using Pole.Features.Audit.Contracts;
using Pole.Features.DeploymentTargets.Domain;

namespace Pole.Features.DeploymentTargets.Application.Auditing;

/// <summary>
///     Platform audit actions of deployment targets. A target is named by its display name. Connections are
///     recorded only by kind and version: kubeconfigs, service-account tokens, certificate authority data and
///     server URLs are never stored. Network sources are recorded by field name only. Validation is exempt
///     because it records observations and changes no configuration.
/// </summary>
internal static class DeploymentTargetAudit
{
    public const string Namespace = "pole/deployment-target";
    public const string Created = Namespace + ".created";
    public const string Updated = Namespace + ".updated";
    public const string NetworkPolicyAttested = Namespace + ".network-policy-attested";
    public const string DeletionRequested = Namespace + ".deletion-requested";
    public const string Deleted = Namespace + ".deleted";
    public const string CredentialsRotated = Namespace + ".credentials-rotated";
    public const string CredentialsRewrapRequested = Namespace + ".credentials-rewrap-requested";

    /// <summary>The startup bootstrap of the first in-cluster target.</summary>
    public static readonly AuditActor Bootstrap = new AuditSystemActor("pole/deployment-target-bootstrap");

    private const string ConnectionKind = "connection.kind";
    private const string ConnectionVersion = "connection.version";

    private static readonly string[] ConfigurationFields =
    [
        "displayName", "enabled", "acceptsWorkloads", "ingress.ingressClassName", "ingress.clusterIssuerName",
        "ingress.publicBaseDomain",
    ];

    public static PlatformAuditActions Actions { get; } = new(
        Namespace,
        [
            new PlatformAuditAction(Created, [.. ConfigurationFields, ConnectionKind, ConnectionVersion]),
            new PlatformAuditAction(Updated, ConfigurationFields),
            new PlatformAuditAction(
                NetworkPolicyAttested,
                [
                    "networkPolicy.enforcement", "networkPolicy.allowIsolationNotEnforced",
                    "networkPolicy.enforcedFromPodStart",
                ]),
            new PlatformAuditAction(DeletionRequested, []),
            new PlatformAuditAction(Deleted, []),
            new PlatformAuditAction(CredentialsRotated, [ConnectionKind, ConnectionVersion]),
            new PlatformAuditAction(CredentialsRewrapRequested, EncryptionKeyAudit.ValueFields),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AppendPlatformAuditRecordRequest CreatedRecord(DeploymentTarget target, AuditActor actor)
    {
        var changes = Configuration(null, target);
        changes.Add(AuditChange.WithValues(ConnectionKind, null, target.Connection.Kind.ToString()));
        changes.Add(AuditChange.WithValues(ConnectionVersion, null, Number(target.Connection.Version)));
        return new(Created, actor, [Subject(target)], changes);
    }

    /// <summary>
    ///     The records of an accepted replacement. A configuration change records <c>updated</c>; an operator
    ///     attestation records <c>network-policy-attested</c> with all attested values, even when it only
    ///     confirms the previous evidence. A replacement that changes neither records nothing.
    /// </summary>
    public static IEnumerable<AppendPlatformAuditRecordRequest> UpdatedRecords(
        DeploymentTarget current,
        DeploymentTarget replacement,
        AuditActor actor)
    {
        var configuration = Configuration(current, replacement);
        if (configuration.Count > 0)
            yield return new(Updated, actor, [Subject(replacement)], configuration);

        var before = current.WorkloadConfiguration.NetworkPolicy;
        var after = replacement.WorkloadConfiguration.NetworkPolicy;
        if (Equals(before, after))
            yield break;

        yield return new(
            NetworkPolicyAttested,
            actor,
            [Subject(replacement)],
            [
                AuditChange.WithValues("networkPolicy.enforcement", Enforcement(before), Enforcement(after)),
                AuditChange.WithValues(
                    "networkPolicy.allowIsolationNotEnforced",
                    AllowsUnenforced(before),
                    AllowsUnenforced(after)),
                AuditChange.WithValues(
                    "networkPolicy.enforcedFromPodStart",
                    before is AttestedNetworkPolicy ? Flag(current.WorkloadConfiguration.EnforcedFromPodStart) : null,
                    Flag(replacement.WorkloadConfiguration.EnforcedFromPodStart)),
            ]);
    }

    public static AppendPlatformAuditRecordRequest DeletionRequestedRecord(DeploymentTarget target, AuditActor actor) =>
        new(DeletionRequested, actor, [Subject(target)], []);

    public static AppendPlatformAuditRecordRequest DeletedRecord(DeploymentTarget target, AuditActor actor) =>
        new(Deleted, actor, [Subject(target)], []);

    public static AppendPlatformAuditRecordRequest CredentialsRotatedRecord(
        DeploymentTarget current,
        DeploymentTarget replacement,
        AuditActor actor) => new(
        CredentialsRotated,
        actor,
        [Subject(replacement)],
        [
            AuditChange.WithValues(
                ConnectionKind,
                current.Connection.Kind.ToString(),
                replacement.Connection.Kind.ToString()),
            AuditChange.WithValues(
                ConnectionVersion,
                Number(current.Connection.Version),
                Number(replacement.Connection.Version)),
        ]);

    public static AppendPlatformAuditRecordRequest CredentialsRewrapRequestedRecord(
        EnvelopeEncryptionKeyReference key,
        AuditActor actor) => EncryptionKeyAudit.Record(CredentialsRewrapRequested, key, actor);

    private static AuditSubject Subject(DeploymentTarget target) => new(Namespace, target.Id, target.DisplayName, null);

    private static List<AuditChange> Configuration(DeploymentTarget? before, DeploymentTarget after)
    {
        var changes = new List<AuditChange>();
        Value(changes, "displayName", before?.DisplayName, after.DisplayName);
        Value(changes, "enabled", Flag(before?.Enabled), Flag(after.Enabled));
        Value(changes, "acceptsWorkloads", Flag(before?.AcceptsWorkloads), Flag(after.AcceptsWorkloads));
        var ingressBefore = before?.WorkloadConfiguration.Ingress;
        var ingressAfter = after.WorkloadConfiguration.Ingress;
        Value(changes, "ingress.ingressClassName", ingressBefore?.IngressClassName, ingressAfter?.IngressClassName);
        Value(changes, "ingress.clusterIssuerName", ingressBefore?.ClusterIssuerName, ingressAfter?.ClusterIssuerName);
        Value(changes, "ingress.publicBaseDomain", ingressBefore?.PublicBaseDomain, ingressAfter?.PublicBaseDomain);
        var sourcesBefore = before?.WorkloadConfiguration.NetworkSources ?? DeploymentTargetNetworkSources.None;
        if (!sourcesBefore.EquivalentTo(after.WorkloadConfiguration.NetworkSources))
            changes.Add(AuditChange.Named("networkSources"));
        var destinationsBefore = before?.WorkloadConfiguration.NetworkDestinations ??
            DeploymentTargetNetworkDestinations.None;
        if (!destinationsBefore.EquivalentTo(after.WorkloadConfiguration.NetworkDestinations))
            changes.Add(AuditChange.Named("networkDestinations"));
        return changes;
    }

    private static void Value(
        List<AuditChange> changes,
        string field,
        string? before,
        string? after)
    {
        if (!string.Equals(before, after, StringComparison.Ordinal))
            changes.Add(AuditChange.WithValues(field, before, after));
    }

    private static string? Enforcement(DeploymentTargetNetworkPolicy policy) =>
        policy is AttestedNetworkPolicy attested ? attested.Enforcement.ToString() : null;

    private static string? AllowsUnenforced(DeploymentTargetNetworkPolicy policy) =>
        policy is AttestedNetworkPolicy attested ? Flag(attested.AllowIsolationNotEnforced) : null;

    private static string? Flag(bool? value) => value?.ToString().ToLowerInvariant();

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
///     The key a credential rewrap was requested for. The record is written before the first credential is
///     rewrapped and means the rewrap was requested, not that it completed.
/// </summary>
internal static class EncryptionKeyAudit
{
    public const string SubjectType = "pole/encryption-key";

    public static readonly string[] ValueFields =
        ["providerId", "keyId", "keyVersion", "keyWrapAlgorithm", "keyWrapAlgorithmVersion"];

    public static AppendPlatformAuditRecordRequest Record(
        string actionId,
        EnvelopeEncryptionKeyReference key,
        AuditActor actor) => new(
        actionId,
        actor,
        [new AuditSubject(SubjectType, key.KeyId, $"{key.ProviderId}/{key.KeyId} v{key.KeyVersion}", null)],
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
