// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Auditing;

/// <summary>
///     Audit actions of telemetry destinations. The endpoint, protocol and TLS mode are stored with their values;
///     headers and Secret references are recorded by field name only.
/// </summary>
internal static class TelemetryAudit
{
    public const string DestinationNamespace = "pole/telemetry-destination";
    public const string DestinationCreated = DestinationNamespace + ".created";
    public const string DestinationUpdated = DestinationNamespace + ".updated";
    public const string DestinationDeleted = DestinationNamespace + ".deleted";

    public const string EndpointField = "endpoint";
    public const string ProtocolField = "protocol";
    public const string TlsField = "tls";
    public const string HeadersField = "headers";
    public const string CertificateField = "tls.certificate";

    private static readonly string[] ValueFields = [EndpointField, ProtocolField, TlsField];

    public static TenantAuditActions DestinationActions { get; } = new(
        DestinationNamespace,
        [
            new TenantAuditAction(DestinationCreated, AuditVisibility.ResourceReaders, ValueFields),
            new TenantAuditAction(DestinationUpdated, AuditVisibility.ResourceReaders, ValueFields),
            new TenantAuditAction(DestinationDeleted, AuditVisibility.ResourceReaders, []),
        ]);

    public static ActorMutation Created(TelemetryDestination destination) => Mutation(
        destination,
        DestinationCreated,
        Changes(null, destination.Settings));

    public static ActorMutation Updated(TelemetryDestination before, TelemetryDestination after) => Mutation(
        after,
        DestinationUpdated,
        Changes(before.Settings, after.Settings));

    public static ActorMutation Deleted(TelemetryDestination destination) =>
        Mutation(destination, DestinationDeleted, []);

    /// <summary>An accepted request that changed no field, so it leaves no record.</summary>
    public static ActorMutation Unchanged(TelemetryDestination destination) => new(destination.TenantId, []);

    private static ActorMutation Mutation(
        TelemetryDestination destination,
        string actionId,
        IReadOnlyList<AuditChange> changes) => new(
        destination.TenantId,
        [
            new ActorAuditEntry(
                actionId,
                [
                    new AuditSubject(
                        TelemetryResourceTypes.Destination.Value,
                        destination.Id,
                        destination.Name,
                        destination.ResourceGroupId),
                ],
                changes),
        ]);

    private static IReadOnlyList<AuditChange> Changes(
        TelemetryDestinationSettings? before,
        TelemetryDestinationSettings after) => after switch
    {
        ExternalTelemetrySettings external => ExternalChanges(before as ExternalTelemetrySettings, external),
    };

    private static List<AuditChange> ExternalChanges(ExternalTelemetrySettings? before, ExternalTelemetrySettings after)
    {
        var changes = new List<AuditChange>();
        if (before?.Endpoint != after.Endpoint)
            changes.Add(AuditChange.WithValues(EndpointField, before?.Endpoint, after.Endpoint));
        if (before?.Protocol != after.Protocol)
            changes.Add(AuditChange.WithValues(ProtocolField, before?.Protocol.ToString(), after.Protocol.ToString()));
        var modeBefore = before is null ? null : TlsMode(before.Tls);
        if (modeBefore != TlsMode(after.Tls))
            changes.Add(AuditChange.WithValues(TlsField, modeBefore, TlsMode(after.Tls)));
        if ((before?.Tls as CustomCaTls)?.Certificate != (after.Tls as CustomCaTls)?.Certificate)
            changes.Add(AuditChange.Named(CertificateField));
        if (!(before?.Headers ?? []).SequenceEqual(after.Headers))
            changes.Add(AuditChange.Named(HeadersField));
        return changes;
    }

    private static string TlsMode(TelemetryTls tls) => tls switch
    {
        SystemTrustTls => "SystemTrust",
        CustomCaTls => "CustomCa",
        InsecureTls => "Insecure",
    };
}
