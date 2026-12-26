// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Frozen;

namespace Pole.Features.Audit.Application.Records;

/// <summary>A registered action as the record factory sees it: its ID and the fields whose values it stores.</summary>
internal interface IRegisteredAuditAction
{
    string Id { get; }

    FrozenSet<string> ValueFields { get; }
}

/// <summary>One feature's contribution to a catalog, before validation.</summary>
internal sealed record AuditActionContribution<TAction>(
    string Namespace,
    IReadOnlyList<TAction> Actions
);

/// <summary>
///     Validates the contributions of one catalog: namespaces, action IDs inside their owner's namespace,
///     allowed value fields and duplicates. Tenant and platform catalogs are validated alike but separately.
/// </summary>
internal static class AuditActionRegistry
{
    public static FrozenDictionary<string, TRegistered> Build<TAction, TRegistered>(
        string catalog,
        IEnumerable<AuditActionContribution<TAction>> contributions,
        Func<TAction, string> id,
        Func<TAction, IReadOnlyList<string>> valueFields,
        Func<TAction, string?> validate,
        Func<TAction, TRegistered> register)
    {
        var failures = new List<string>();
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        var actions = new Dictionary<string, TRegistered>(StringComparer.Ordinal);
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
                var failure = Validate(contribution.Namespace, id(action), valueFields(action)) ?? validate(action);
                if (failure is not null)
                {
                    failures.Add(failure);
                    continue;
                }

                if (!actions.TryAdd(id(action), register(action)))
                    failures.Add($"Audit action '{id(action)}' is registered more than once.");
            }
        }

        if (failures.Count > 0)
            throw new InvalidOperationException(
                $"Invalid {catalog} audit action registrations: " + string.Join(" ", failures));

        return actions.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static string? Validate(
        string owner,
        string? actionId,
        IReadOnlyList<string> valueFields)
    {
        var prefix = owner + ".";
        if (actionId is null || !actionId.StartsWith(prefix, StringComparison.Ordinal) ||
            !AuditIdentifiers.IsActionName(actionId[prefix.Length..]) ||
            actionId.Length > AuditIdentifiers.MaximumIdentifierLength)
            return $"Audit action '{actionId}' must be '{prefix}' followed by a lowercase hyphenated name.";

        if (valueFields.Any(field => !AuditIdentifiers.IsFieldName(field)))
            return $"Audit action '{actionId}' allows a field name that is not a camelCase path.";

        return valueFields.Distinct(StringComparer.Ordinal).Count() == valueFields.Count
            ? null
            : $"Audit action '{actionId}' allows the same field more than once.";
    }
}
