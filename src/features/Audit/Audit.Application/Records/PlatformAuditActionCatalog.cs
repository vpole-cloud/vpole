// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Frozen;
using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Application.Records;

internal sealed record RegisteredPlatformAuditAction(
    string Id,
    FrozenSet<string> ValueFields
) : IRegisteredAuditAction;

/// <summary>
///     The platform audit actions registered by every feature, validated like the tenant catalog and
///     independently of it. Construction fails, and so does startup, on an invalid registration.
/// </summary>
public sealed class PlatformAuditActionCatalog
{
    private readonly FrozenDictionary<string, RegisteredPlatformAuditAction> _actions;

    public PlatformAuditActionCatalog(IEnumerable<PlatformAuditActions> contributions)
    {
        ArgumentNullException.ThrowIfNull(contributions);

        _actions = AuditActionRegistry.Build(
            "platform",
            contributions.Select(contribution =>
                new AuditActionContribution<PlatformAuditAction>(contribution.Namespace, contribution.Actions)),
            action => action.Id,
            action => action.ValueFields,
            _ => null,
            action => new RegisteredPlatformAuditAction(
                action.Id,
                action.ValueFields.ToFrozenSet(StringComparer.Ordinal)));
    }

    public IReadOnlyCollection<string> ActionIds => _actions.Keys;

    public bool IsRegistered(string actionId) => _actions.ContainsKey(actionId);

    internal RegisteredPlatformAuditAction Resolve(string actionId) =>
        _actions.TryGetValue(actionId, out var action)
            ? action
            : throw new InvalidOperationException($"Platform audit action '{actionId}' is not registered.");
}
