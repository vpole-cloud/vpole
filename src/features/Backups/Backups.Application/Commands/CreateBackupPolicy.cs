// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using MongoDB.Bson;
using Pole.Actors;
using Pole.Features.Backups.Application.Archives;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Policies;
using Pole.Features.Backups.Contracts;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Mediator;

namespace Pole.Features.Backups.Application.Commands;

/// <summary>The IDs that an automation actor accepted for a new policy.</summary>
public sealed record AcceptedBackupPolicyCreation(
    string PolicyId,
    AuthorizedResource Service,
    string DestinationId
);

/// <summary>
///     Backs a database up to a destination on a schedule. The policy belongs to the group of the database, so the user
///     needs the permission there and on the destination.
/// </summary>
[RequiresTenantPermission(BackupsPermissions.Write)]
public sealed record CreateBackupPolicy(
    string TenantId,
    string Name,
    ResourceReference Service,
    string Destination,
    string Schedule,
    int RetentionDays,
    bool Suspended = false,
    AcceptedBackupPolicyCreation? Accepted = null
) : IMediatorRequest<BackupCommandOutcome>, ITenantResourceCommand, ITenantResourceByKindOperation,
    ITenantMultiResourceOperation
{
    string ITenantResourceCommand.ResourceKind => BackupDeclarationKinds.Policy;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    ResourceReference ITenantResourceByKindOperation.PrimaryResource => Service;
    string ITenantResourceByKindOperation.PrimaryResourceKindField => "service.kind";
    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => [DestinationTarget];

    internal ResourceTarget DestinationTarget => BackupPolicyTargets.Destination(Destination);
}

public sealed class CreateBackupPolicyCommandValidator : AbstractValidator<CreateBackupPolicy>
{
    public CreateBackupPolicyCommandValidator()
    {
        RuleFor(command => command.Name).NewBackupName();
        RuleFor(command => command.Service).NotNull();
        When(
            command => command.Service is not null,
            () => RuleFor(command => command.Service.Name).ExistingName("database"));
        RuleFor(command => command.Destination).ExistingName("backup destination");
        RuleFor(command => command.Schedule).UtcSchedule();
        RuleFor(command => command.RetentionDays).GreaterThan(0);
    }
}

internal sealed class CreateBackupPolicyCommandHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    BackupPolicyWrites writes,
    BackupCommandTransaction transaction
) : IMediatorOutcomeHandler<CreateBackupPolicy, BackupCommandOutcome>
{
    public Task<BackupCommandOutcome> HandleAsync(CreateBackupPolicy command, CancellationToken cancellationToken)
    {
        var accepted = Resolve(command, actors.Current);
        var created = new NewBackupPolicy(
            command.TenantId,
            accepted.PolicyId,
            command.Name,
            accepted.Service.ResourceTypeName,
            accepted.Service.ResourceId,
            new(accepted.DestinationId, command.Schedule, command.Suspended, command.RetentionDays));
        return transaction.RunAsync(
            async (session, token) => await writes.StoreAsync(created, session, token) switch
            {
                StoredBackupPolicy stored => new StoredBackupChange(stored.Policy, stored.AuditEntry),
                BackupPolicyNameAlreadyExists error => new BackupCommandError(error),
                BackupPolicySourceAlreadyBound error => new BackupCommandError(error),
                BackupPolicyDestinationUnavailable error => new BackupCommandError(error),
                BackupSourceUnavailable error => new BackupCommandError(error),
                BackupSourceUnsupported error => new BackupCommandError(error),
                BackupSourcePlacementUnavailable error => new BackupCommandError(error),
                BackupSourceRevisionChanged error => new BackupCommandError(error),
                BackupDestinationPlacementUnavailable error => new BackupCommandError(error),
                BackupRetentionInvalid error => new BackupCommandError(error),
            },
            cancellationToken);
    }

    /// <summary>
    ///     The IDs that were authorized for the names: for a user by role, for Git by its accepted plan. No name is looked
    ///     up again, because it can belong to another resource by now.
    /// </summary>
    private AcceptedBackupPolicyCreation Resolve(CreateBackupPolicy command, Actor actor) =>
        authorizedNames.ResourceOf(command, actor) is { } service &&
        authorizedNames.TargetIdOf(command, command.DestinationTarget, actor) is { } destinationId
            ? new AcceptedBackupPolicyCreation(ObjectId.GenerateNewId().ToString(), service, destinationId)
            : command.Accepted ?? throw new InvalidOperationException(
                "An automation actor creates a backup policy only with the IDs that it accepted.");
}
