// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Backups.Application.Archives;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Policies;
using Pole.Features.Backups.Contracts;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Mediator;

namespace Pole.Features.Backups.Application.Commands;

/// <summary>The IDs that an automation actor accepted for an existing policy.</summary>
public sealed record AcceptedBackupPolicy(
    string PolicyId,
    string DestinationId
);

/// <summary>
///     Changes the schedule, the retention or the destination of a policy. Another destination starts a new archive. The
///     old one keeps its copies, and vPole no longer removes them. The database never changes, so the command does not name
///     it.
/// </summary>
[RequiresTenantPermission(BackupsPermissions.Write)]
public sealed record ConfigureBackupPolicy(
    string TenantId,
    string Name,
    string Destination,
    string Schedule,
    int RetentionDays,
    bool Suspended = false,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    AcceptedBackupPolicy? Accepted = null
) : IMediatorRequest<BackupCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<BackupPolicy>,
    ITenantMultiResourceOperation
{
    string ITenantResourceCommand.ResourceKind => BackupDeclarationKinds.Policy;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceByNameOperation.ResourceName => Name;
    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => [DestinationTarget];

    internal ResourceTarget DestinationTarget => BackupPolicyTargets.Destination(Destination);
}

public sealed class ConfigureBackupPolicyCommandValidator : AbstractValidator<ConfigureBackupPolicy>
{
    public ConfigureBackupPolicyCommandValidator()
    {
        RuleFor(command => command.Destination).ExistingName("backup destination");
        RuleFor(command => command.Schedule).UtcSchedule();
        RuleFor(command => command.RetentionDays).GreaterThan(0);
    }
}

internal static class BackupPolicyTargets
{
    /// <summary>A policy starts an archive in its destination, so it needs write access there.</summary>
    public static ResourceTarget Destination(string name) => ResourceTarget.KnownByName(
        BackupResourceTypes.Destination.Value,
        name,
        ResourceAccess.Write);
}

internal sealed class ConfigureBackupPolicyCommandHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    IMongoCollection<BackupPolicy> policies,
    IGitOwnership ownership,
    BackupPolicyWrites writes,
    BackupCommandTransaction transaction
) : IMediatorOutcomeHandler<ConfigureBackupPolicy, BackupCommandOutcome>
{
    public Task<BackupCommandOutcome> HandleAsync(ConfigureBackupPolicy command, CancellationToken cancellationToken)
    {
        var accepted = Resolve(command, actors.Current);
        var settings = new BackupPolicySettings(
            accepted.DestinationId,
            command.Schedule,
            command.Suspended,
            command.RetentionDays);
        return transaction.ChangeAsync(
            new BackupCommandTarget(
                command.TenantId,
                BackupDeclarationKinds.Policy,
                command.Name,
                accepted.PolicyId,
                command.ExpectedVersions),
            policies,
            (
                current, session,
                token) => ConfigureAsync(current, settings, session, token),
            cancellationToken);
    }

    private AcceptedBackupPolicy Resolve(ConfigureBackupPolicy command, Actor actor) =>
        authorizedNames.IdOf(command, actor) is { } policyId &&
        authorizedNames.TargetIdOf(command, command.DestinationTarget, actor) is { } destinationId
            ? new AcceptedBackupPolicy(policyId, destinationId)
            : command.Accepted ?? throw new InvalidOperationException(
                "An automation actor configures a backup policy only with the IDs that it accepted.");

    private async Task<BackupCommandStep> ConfigureAsync(
        BackupPolicy current,
        BackupPolicySettings settings,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (!await ownership.AllowsApplyAsync(
                new GitOwnedResourceRequest(current.TenantId, BackupDeclarationKinds.Policy, current.Id),
                session,
                cancellationToken))
            return new BackupCommandError(new BackupPolicyGitOwned());

        return await writes.ReconfigureAsync(current, settings, session, cancellationToken) switch
        {
            StoredBackupPolicy stored => new StoredBackupChange(stored.Policy, stored.AuditEntry),
            BackupPolicyStopping error => new BackupCommandError(error),
            BackupPolicyDestinationUnavailable error => new BackupCommandError(error),
            BackupSourceUnavailable error => new BackupCommandError(error),
            BackupSourceUnsupported error => new BackupCommandError(error),
            BackupSourcePlacementUnavailable error => new BackupCommandError(error),
            BackupSourceRevisionChanged error => new BackupCommandError(error),
            BackupDestinationPlacementUnavailable error => new BackupCommandError(error),
            BackupRetentionInvalid error => new BackupCommandError(error),
        };
    }
}
