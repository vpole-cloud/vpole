// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;

namespace Pole.Features.WebServices.Domain;

/// <summary>
///     A program with its arguments, as the process gets them: there is no shell. Two lists with the same text are equal,
///     which a list in a record is not, so saving an unchanged command starts no release.
/// </summary>
public sealed record ProcessArguments(
    ImmutableList<string> Values
)
{
    public const int MaximumCount = 64;
    public const int MaximumLength = 1024;

    public bool Equals(ProcessArguments? other) =>
        other is not null && Values.SequenceEqual(other.Values, StringComparer.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var value in Values)
            hash.Add(value, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    /// <summary>Whether these values name a program first and a process can start with them.</summary>
    public static bool IsValidCommand(IReadOnlyCollection<string>? values) =>
        AreValid(values) && !string.IsNullOrWhiteSpace(values!.First());

    /// <summary>
    ///     Whether a process can take these values. The operating system ends an argument at a null character, and
    ///     Kubernetes reads an empty list as no list.
    /// </summary>
    public static bool AreValid(IReadOnlyCollection<string>? values) =>
        values is { Count: > 0 and <= MaximumCount } &&
        values.All(value => value is { Length: <= MaximumLength } && !value.Contains('\0'));
}
