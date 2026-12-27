// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using FluentValidation;
using Pole.Features.Backups.Domain;

namespace Pole.Features.Backups.Application.Configuration;

public static class BackupInputRules
{
    internal static void NewBackupName<T>(this IRuleBuilderInitial<T, string> name) => name.Must(BackupName.IsValid)
        .WithMessage(
            "Name must start with a lowercase letter, end with a letter or digit, and contain only lowercase " +
            $"letters, digits and hyphens (at most {BackupName.MaximumLength} characters).");

    public static bool ValidEndpoint(string? endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 &&
        uri.Fragment.Length == 0 && uri.AbsolutePath == "/";

    public static bool ValidBucket(string? bucket) => bucket is { Length: >= 3 and <= 63 } &&
        Regex.IsMatch(bucket, "^[a-z0-9][a-z0-9.-]*[a-z0-9]$");

    public static bool ValidPrefix(string? prefix) => prefix is { Length: <= 512 } && !prefix.Any(char.IsControl) &&
        prefix.Split('/').All(segment => segment != ".." && segment != ".");
}
