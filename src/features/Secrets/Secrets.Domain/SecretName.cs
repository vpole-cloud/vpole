// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.Secrets.Domain;

/// <summary>
///     The one rule for a name that a user or a manifest chooses for a Secret or a binding: a short technical name.
///     Names that vPole generates for provider credentials are longer, so nobody can choose one of them.
/// </summary>
public static class SecretName
{
    public const int MaximumLength = 30;

    public static bool IsValid(string? value) =>
        ResourceTechnicalName.IsValid(value) && value is { Length: <= MaximumLength };
}
