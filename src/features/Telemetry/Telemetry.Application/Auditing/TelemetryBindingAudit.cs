// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Auditing;

/// <summary>
///     Audit actions of bindings and group defaults. A record names the resource or the group, and then the new
///     destination as a subject of its own group, so a reader who cannot see that group does not learn its name.
/// </summary>
internal static class TelemetryBindingAudit
{
    public const string BindingNamespace = "pole/telemetry-binding";
    public const string BindingSet = BindingNamespace + ".set";
    public const string BindingRemoved = BindingNamespace + ".removed";
    public const string DefaultNamespace = "pole/telemetry-group-default";
    public const string DefaultSetAction = DefaultNamespace + ".set";
    public const string DefaultRemovedAction = DefaultNamespace + ".removed";

    public const string DeliveryField = "delivery";
    public const string SignalsField = "signals";
    public const string DestinationField = "destination";

    private const string ResourceGroupSubject = "pole/resource-group";

    public static TenantAuditActions BindingActions { get; } = new(
        BindingNamespace,
        [
            new TenantAuditAction(BindingSet, AuditVisibility.ResourceReaders, [DeliveryField, SignalsField]),
            new TenantAuditAction(BindingRemoved, AuditVisibility.ResourceReaders, []),
        ]);

    public static TenantAuditActions DefaultActions { get; } = new(
        DefaultNamespace,
        [
            new TenantAuditAction(DefaultSetAction, AuditVisibility.ResourceReaders, [DeliveryField, SignalsField]),
            new TenantAuditAction(DefaultRemovedAction, AuditVisibility.ResourceReaders, []),
        ]);

    public static ActorMutation Set(
        RegisteredResource resource,
        TelemetryBinding? before,
        TelemetryBinding after,
        TelemetryDestination? destination) => Mutation(
        resource.TenantId,
        BindingSet,
        Resource(resource),
        destination,
        Changes(before?.Delivery, after.Delivery));

    public static ActorMutation Removed(RegisteredResource resource) => Mutation(
        resource.TenantId,
        BindingRemoved,
        Resource(resource),
        null,
        []);

    public static ActorMutation DefaultSet(
        string groupName,
        TelemetryGroupDefault? before,
        TelemetryGroupDefault after,
        TelemetryDestination destination) => Mutation(
        after.TenantId,
        DefaultSetAction,
        Group(groupName, after),
        destination,
        Changes(before?.Delivery, after.Delivery));

    public static ActorMutation DefaultRemoved(string groupName, TelemetryGroupDefault groupDefault) => Mutation(
        groupDefault.TenantId,
        DefaultRemovedAction,
        Group(groupName, groupDefault),
        null,
        []);

    private static ActorMutation Mutation(
        string tenantId,
        string actionId,
        AuditSubject subject,
        TelemetryDestination? destination,
        IReadOnlyList<AuditChange> changes) => new(
        tenantId,
        [
            new ActorAuditEntry(
                actionId,
                destination is null
                    ? [subject]
                    :
                    [
                        subject,
                        new AuditSubject(
                            TelemetryResourceTypes.Destination.Value,
                            destination.Id,
                            destination.Name,
                            destination.ResourceGroupId),
                    ],
                changes),
        ]);

    private static AuditSubject Resource(RegisteredResource resource) => new(
        resource.ResourceTypeId.Value,
        resource.ResourceId,
        resource.DisplayName,
        resource.ResourceGroupId);

    private static AuditSubject Group(string name, TelemetryGroupDefault groupDefault) => new(
        ResourceGroupSubject,
        groupDefault.ResourceGroupId,
        name,
        groupDefault.ResourceGroupId);

    private static List<AuditChange> Changes(TelemetryDelivery? before, TelemetryDelivery after)
    {
        var changes = new List<AuditChange>();
        var kindBefore = before is null ? null : Kind(before);
        if (kindBefore != Kind(after))
            changes.Add(AuditChange.WithValues(DeliveryField, kindBefore, Kind(after)));
        if ((before as DestinationDelivery)?.DestinationId != (after as DestinationDelivery)?.DestinationId)
            changes.Add(AuditChange.Named(DestinationField));
        if (Signals(before) != Signals(after))
            changes.Add(AuditChange.WithValues(SignalsField, Signals(before), Signals(after)));
        return changes;
    }

    private static string Kind(TelemetryDelivery delivery) => delivery switch
    {
        DestinationDelivery => "Destination",
        OptedOutDelivery => "OptedOut",
    };

    private static string? Signals(TelemetryDelivery? delivery) =>
        delivery is DestinationDelivery { Signals: var signals }
            ? string.Join(
                ", ",
                new[]
                {
                    signals.Logs ? "Logs" : null, signals.Metrics ? "Metrics" : null, signals.Traces ? "Traces" : null,
                }.OfType<string>())
            : null;
}
