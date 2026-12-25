// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Domain;

/// <summary>The one name rule of a new connection: a technical name of at most 30 characters.</summary>
public static class ResourceConnectionName
{
    public const int MaximumLength = 30;

    public static bool IsValid(string? value) =>
        ResourceTechnicalName.IsValid(value) && value is { Length: <= MaximumLength };

    public static string Require(string value) => IsValid(value)
        ? value
        : throw new ArgumentException(
            "A connection name must be a lowercase DNS label of at most 30 characters beginning with a letter.",
            nameof(value));
}
