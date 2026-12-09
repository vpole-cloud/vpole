// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;

namespace Pole.Features.Audit.Application.Records;

/// <summary>Formats and limits of stored audit identifiers and text.</summary>
internal static partial class AuditIdentifiers
{
    public const int MaximumSubjects = 8;
    public const int MaximumChanges = 64;
    public const int MaximumIdentifierLength = 128;
    public const int MaximumTextLength = 256;
    public const int MaximumValueLength = 512;

    /// <summary>Lowercase path segments such as <c>pole/web-service</c>.</summary>
    public static bool IsNamespacedType(string? value) =>
        value is { Length: > 0 and <= MaximumIdentifierLength } && NamespacedTypePattern().IsMatch(value);

    /// <summary>An action name such as <c>deletion-requested</c>, appended to its owner's namespace.</summary>
    public static bool IsActionName(string? value) =>
        value is { Length: > 0 } && ActionNamePattern().IsMatch(value);

    /// <summary>A camelCase field path such as <c>image.tag</c> or <c>environmentVariables</c>.</summary>
    public static bool IsFieldName(string? value) =>
        value is { Length: > 0 and <= MaximumIdentifierLength } && FieldNamePattern().IsMatch(value);

    public static bool IsIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaximumIdentifierLength;

    /// <summary>Shortens display text without splitting a surrogate pair, so a long name never blocks a change.</summary>
    public static string LimitText(string value)
    {
        if (value.Length <= MaximumTextLength)
            return value;

        var length = MaximumTextLength - 1;
        if (char.IsHighSurrogate(value[length - 1]))
            length--;

        return string.Concat(value.AsSpan(0, length), "…");
    }

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*(?:/[a-z0-9]+(?:-[a-z0-9]+)*)+$")]
    private static partial Regex NamespacedTypePattern();

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$")]
    private static partial Regex ActionNamePattern();

    [GeneratedRegex("^[a-z][A-Za-z0-9]*(?:\\.[a-z][A-Za-z0-9]*)*$")]
    private static partial Regex FieldNamePattern();
}
