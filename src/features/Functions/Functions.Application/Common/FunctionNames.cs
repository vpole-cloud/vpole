// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.Functions.Application.Common;

/// <summary>The one name rule of a new Function App: a technical name of at most 30 characters.</summary>
public static class FunctionAppName
{
    public const int MaximumLength = 30;

    public static bool IsValid(string? value) =>
        ResourceTechnicalName.IsValid(value) && value is { Length: <= MaximumLength };
}

/// <summary>
///     The one rule for the route of a new Function App. The route is a part of a public address and not the name of a
///     resource, so it may be as long as a DNS label.
/// </summary>
public static class FunctionRoute
{
    public const int MinimumLength = 3;
    public const int MaximumLength = ResourceTechnicalName.MaximumLength;

    public static bool IsValid(string? value) => ResourceTechnicalName.IsValid(value) &&
        value is { Length: >= MinimumLength } && !IsReserved(value);

    /// <summary>Paths that vPole itself serves, or may serve, next to the functions.</summary>
    public static bool IsReserved(string? value) => value is "api" or "functions" or "health" or "internal";
}
