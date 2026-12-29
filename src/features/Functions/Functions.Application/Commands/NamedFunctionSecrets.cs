// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Contracts;

namespace Pole.Features.Functions.Application.Commands;

/// <summary>
///     The Secrets that a user's command names. Reading a Secret is enough to name it; its value still needs a binding
///     for the app.
/// </summary>
internal static class NamedFunctionSecrets
{
    public static IEnumerable<ResourceTarget> TargetsOf(FunctionAppSpec? spec) => NamesOf(spec).Select(TargetOf);

    /// <summary>The IDs that the user was authorized for with this command instance; no name is looked up again.</summary>
    public static ImmutableDictionary<string, string> IdsOf(
        FunctionAppSpec spec,
        ITenantOperation command,
        AuthorizedNames authorizedNames,
        Actor actor) => NamesOf(spec)
        .ToImmutableDictionary(
            name => name,
            name => authorizedNames.TargetIdOf(command, TargetOf(name), actor)!,
            StringComparer.Ordinal);

    /// <summary>Authorization runs before validation, so any part of the spec can still be missing.</summary>
    private static IEnumerable<string> NamesOf(FunctionAppSpec? spec) => spec?.Configuration
        ?.SecretReferences
        ?.Values
        .Select(reference => reference?.Secret ?? "")
        .Distinct(StringComparer.Ordinal) ?? [];

    private static ResourceTarget TargetOf(string name) => ResourceTarget.KnownByName(
        SecretResourceType.Id.Value,
        name,
        ResourceAccess.Read);
}
