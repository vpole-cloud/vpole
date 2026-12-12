// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Frozen;
using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Application.Records;

internal sealed record RegisteredTenantAuditAction(
    string Id,
    AuditRecordVisibility Visibility,
    FrozenSet<string> ValueFields
) : IRegisteredAuditAction;

/// <summary>
///     The tenant audit actions registered by every feature. Construction fails, and so does startup,
///     when a namespace or action ID is malformed, outside its owner's namespace or registered twice.
/// </summary>
public sealed class TenantAuditActionCatalog
{
    private readonly FrozenDictionary<string, RegisteredTenantAuditAction> _actions;

    public TenantAuditActionCatalog(IEnumerable<TenantAuditActions> contributions)
    {
        ArgumentNullException.ThrowIfNull(contributions);

        _actions = AuditActionRegistry.Build(
            "tenant",
            contributions.Select(contribution =>
                new AuditActionContribution<TenantAuditAction>(contribution.Namespace, contribution.Actions)),
            action => action.Id,
            action => action.ValueFields,
            action => Enum.IsDefined(action.Visibility)
                ? null
                : $"Audit action '{action.Id}' has an unknown visibility.",
            ToRegistered);
    }

    public IReadOnlyCollection<string> ActionIds => _actions.Keys;

    public bool IsRegistered(string actionId) => _actions.ContainsKey(actionId);

    internal RegisteredTenantAuditAction Resolve(string actionId) =>
        _actions.TryGetValue(actionId, out var action)
            ? action
            : throw new InvalidOperationException($"Audit action '{actionId}' is not registered.");

    private static RegisteredTenantAuditAction ToRegistered(TenantAuditAction action) => new(
        action.Id,
        action.Visibility switch
        {
            AuditVisibility.ResourceReaders => AuditRecordVisibility.ResourceReaders,
            AuditVisibility.Administrators => AuditRecordVisibility.Administrators,
            _ => throw new ArgumentOutOfRangeException(nameof(action), action.Visibility, "Unknown visibility."),
        },
        action.ValueFields.ToFrozenSet(StringComparer.Ordinal));
}
