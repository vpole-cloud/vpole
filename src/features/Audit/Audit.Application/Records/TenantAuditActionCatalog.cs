// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Frozen;
using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Application.Records;

internal sealed record RegisteredTenantAuditAction(
    string Id,
    AuditRecordVisibility Visibility,
    FrozenSet<string> ValueFields
);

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

        var failures = new List<string>();
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        var actions = new Dictionary<string, RegisteredTenantAuditAction>(StringComparer.Ordinal);
        foreach (var contribution in contributions)
        {
            if (!AuditIdentifiers.IsNamespacedType(contribution.Namespace))
            {
                failures.Add($"Audit namespace '{contribution.Namespace}' must contain lowercase path segments.");
                continue;
            }

            if (!namespaces.Add(contribution.Namespace))
                failures.Add($"Audit namespace '{contribution.Namespace}' is registered more than once.");

            foreach (var action in contribution.Actions)
            {
                var failure = Validate(contribution.Namespace, action);
                if (failure is not null)
                {
                    failures.Add(failure);
                    continue;
                }

                if (!actions.TryAdd(action.Id, ToRegistered(action)))
                    failures.Add($"Audit action '{action.Id}' is registered more than once.");
            }
        }

        if (failures.Count > 0)
            throw new InvalidOperationException(
                "Invalid tenant audit action registrations: " + string.Join(" ", failures));

        _actions = actions.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public IReadOnlyCollection<string> ActionIds => _actions.Keys;

    public bool IsRegistered(string actionId) => _actions.ContainsKey(actionId);

    internal RegisteredTenantAuditAction Resolve(string actionId) =>
        _actions.TryGetValue(actionId, out var action)
            ? action
            : throw new InvalidOperationException($"Audit action '{actionId}' is not registered.");

    private static string? Validate(string owner, TenantAuditAction action)
    {
        var prefix = owner + ".";
        if (action.Id is null || !action.Id.StartsWith(prefix, StringComparison.Ordinal) ||
            !AuditIdentifiers.IsActionName(action.Id[prefix.Length..]) ||
            action.Id.Length > AuditIdentifiers.MaximumIdentifierLength)
            return $"Audit action '{action.Id}' must be '{prefix}' followed by a lowercase hyphenated name.";

        if (!Enum.IsDefined(action.Visibility))
            return $"Audit action '{action.Id}' has an unknown visibility.";

        if (action.ValueFields.Any(field => !AuditIdentifiers.IsFieldName(field)))
            return $"Audit action '{action.Id}' allows a field name that is not a camelCase path.";

        return action.ValueFields.Distinct(StringComparer.Ordinal).Count() == action.ValueFields.Count
            ? null
            : $"Audit action '{action.Id}' allows the same field more than once.";
    }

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
