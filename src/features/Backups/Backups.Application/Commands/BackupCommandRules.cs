// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Domain;

namespace Pole.Features.Backups.Application.Commands;

/// <summary>Says where a destination keeps its copies.</summary>
internal interface IBackupStorageCommand
{
    string Endpoint { get; }
    string Bucket { get; }
    string Prefix { get; }
    BackupStorageCredentials Credentials { get; }
}

/// <summary>The rules that several commands share. No message repeats what the caller sent.</summary>
internal static class BackupCommandRules
{
    // Resources made before a name rule keep their names, so this only refuses what no name can contain.
    public static void ExistingName<T>(this IRuleBuilderInitial<T, string> name, string what) => name
        .Must(value => !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl))
        .WithMessage($"Give the name of the {what}.");

    public static void StorageRules<T>(this AbstractValidator<T> validator)
        where T : IBackupStorageCommand
    {
        validator.RuleFor(command => command.Endpoint).StorageEndpoint();
        validator.RuleFor(command => command.Bucket).StorageBucket();
        validator.RuleFor(command => command.Prefix).StoragePrefix();
        validator.RuleFor(command => command.Credentials).NotNull();
        validator.When(
            command => command.Credentials is not null,
            () =>
            {
                validator.RuleFor(command => command.Credentials.Secret).ExistingName("Secret");
                validator.RuleFor(command => command.Credentials.AccessKeyIdKey).CredentialKey();
                validator.RuleFor(command => command.Credentials.SecretAccessKeyKey).CredentialKey();
                validator.RuleFor(command => command.Credentials.SecretAccessKeyKey)
                    .NotEqual(command => command.Credentials.AccessKeyIdKey)
                    .WithMessage("Select two distinct credential keys.");
            });
    }

    /// <summary>The storage with the ID of the Secret that was authorized for its name.</summary>
    public static BackupStorage StorageWith(this IBackupStorageCommand command, string credentialSecretId) => new(
        command.Endpoint,
        command.Bucket,
        command.Prefix.Trim('/'),
        credentialSecretId,
        command.Credentials.AccessKeyIdKey,
        command.Credentials.SecretAccessKeyKey);
}
