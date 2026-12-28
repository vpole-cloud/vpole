// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using FluentValidation;
using Pole.Features.Backups.Domain;
using Pole.Features.Secrets.Contracts;
using Pole.Scheduling;

namespace Pole.Features.Backups.Application.Configuration;

public static class BackupInputRules
{
    internal static void NewBackupName<T>(this IRuleBuilderInitial<T, string> name) => name.Must(BackupName.IsValid)
        .WithMessage(
            "Name must start with a lowercase letter, end with a letter or digit, and contain only lowercase " +
            $"letters, digits and hyphens (at most {BackupName.MaximumLength} characters).");

    internal static void StorageEndpoint<T>(this IRuleBuilderInitial<T, string> endpoint) => endpoint
        .Must(ValidEndpoint)
        .WithMessage("Use an HTTP(S) origin without credentials, path, query or fragment.");

    internal static void StorageBucket<T>(this IRuleBuilderInitial<T, string> bucket) => bucket.Must(ValidBucket)
        .WithMessage("Use a valid bucket name of 3 to 63 characters.");

    internal static void StoragePrefix<T>(this IRuleBuilderInitial<T, string> prefix) => prefix.Must(ValidPrefix)
        .WithMessage("Use a prefix of at most 512 characters without control characters or relative path segments.");

    internal static void CredentialKey<T>(this IRuleBuilderInitial<T, string> key) => key
        .Must(SecretKeyReferenceRules.ValidKey)
        .WithMessage("Use a valid Secret key name.");

    internal static void UtcSchedule<T>(this IRuleBuilderInitial<T, string> schedule) => schedule.MaximumLength(120)
        .Must(value => UtcCronSchedule.TryParse(value, out _))
        .WithMessage("Use a five-field UTC cron expression.");

    public static bool ValidEndpoint(string? endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 &&
        uri.Fragment.Length == 0 && uri.AbsolutePath == "/";

    public static bool ValidBucket(string? bucket) => bucket is { Length: >= 3 and <= 63 } &&
        Regex.IsMatch(bucket, "^[a-z0-9][a-z0-9.-]*[a-z0-9]$");

    public static bool ValidPrefix(string? prefix) => prefix is { Length: <= 512 } && !prefix.Any(char.IsControl) &&
        prefix.Split('/').All(segment => segment != ".." && segment != ".");
}
