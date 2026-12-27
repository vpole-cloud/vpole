// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Pole.Features.Secrets.Application.Declarations;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Contracts;
using Pole.Workloads;

namespace Pole.Features.Secrets.Application.Commands;

/// <summary>The rules that several commands share. No message repeats what the caller sent.</summary>
internal static class SecretCommandRules
{
    public const string SecretKind = "Secret";
    public const string BindingKind = "SecretBinding";

    private const string KeyRule = "letters, digits, underscores, hyphens and dots";

    public static void NewSecretName<T>(this IRuleBuilderInitial<T, string> name) => name
        .Must(ResourceTechnicalName.IsValid)
        .WithMessage(
            "Name must start with a lowercase letter, end with a letter or digit, and contain only lowercase " +
            $"letters, digits and hyphens (at most {ResourceTechnicalName.MaximumLength} characters).");

    public static void SecretPurpose<T>(this IRuleBuilderInitial<T, string> purpose) => purpose
        .Must(value => value is { Length: <= SecretDeclarationRules.MaximumPurposeLength })
        .WithMessage($"Purpose can have at most {SecretDeclarationRules.MaximumPurposeLength} characters.");

    public static void SecretKeys<T>(this IRuleBuilderInitial<T, ImmutableHashSet<string>> keys) => keys
        .Must(value => value is { Count: > 0 and <= SecretKeyReferenceRules.MaximumKeys } &&
            value.All(SecretKeyReferenceRules.ValidKey))
        .WithMessage(
            $"Give 1 to {SecretKeyReferenceRules.MaximumKeys} keys of {KeyRule}, each at most " +
            $"{SecretKeyReferenceRules.MaximumKeyLength} characters long.");

    public static void StorableValues<T>(this IRuleBuilderInitial<T, SecretValues> values) => values
        .Must(value => value is { AreValid: true })
        .WithMessage(
            $"Give values for 1 to {SecretKeyReferenceRules.MaximumKeys} keys of {KeyRule}, together at most " +
            $"{SecretValues.MaximumTotalBytes / 1024} KiB.");

    public static void KeyMappings<T>(this IRuleBuilderInitial<T, ImmutableDictionary<string, string>> mappings) =>
        mappings.Must(value => value is { Count: <= SecretKeyReferenceRules.MaximumKeys } &&
                value.All(pair => SecretKeyReferenceRules.ValidKey(pair.Key) &&
                    SecretKeyReferenceRules.ValidKey(pair.Value)) &&
                value.Values.Distinct(StringComparer.Ordinal).Count() == value.Count)
            .WithMessage($"Map at most {SecretKeyReferenceRules.MaximumKeys} keys to different names of {KeyRule}.");

    public static bool IsText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
}
