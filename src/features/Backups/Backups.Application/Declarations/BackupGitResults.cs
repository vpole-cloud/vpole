// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;
using Pole.Features.Backups.Application.Archives;
using Pole.Features.Backups.Application.Commands;
using Pole.Features.Backups.Application.Destinations;
using Pole.Features.Backups.Application.Policies;
using Pole.Features.Backups.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Mediator;

namespace Pole.Features.Backups.Application.Declarations;

/// <summary>Turns the answer of a command into the result of a Git operation or an approved removal.</summary>
internal static class BackupGitResults
{
    public static GitOperationResult Applied(GitOperation operation, MediatorResult<BackupCommandOutcome> sent) =>
        sent switch
        {
            BackupCommandOutcome outcome => outcome switch
            {
                BackupSaved saved => new GitOperationResult(operation.ResourceId, Changed: saved.Changed),
                BackupCommandError error => error switch
                {
                    ActorDeclined declined => ((GitActorDeclined)declined).Result,
                    BackupDestinationGitOwned or BackupPolicyGitOwned => new GitOperationResult(
                        operation.ResourceId,
                        new GitDeclarationOwnershipConflict()),
                    // The resource disappeared or changed after the plan was made.
                    BackupNameNotFound or BackupRevisionChanged or BackupUpdateConflict => new GitOperationResult(
                        operation.ResourceId,
                        new DeclarationPreconditionsChanged()),
                    _ => new GitOperationResult(operation.ResourceId, Reason(error)),
                },
            },
            // The operation's actor covers exactly this command, and the manifest passed the same rules.
            PipelineRejected rejected => throw new InvalidOperationException(
                $"The pipeline refused a command of its own Git operation: {rejected.Reason.GetType().Name}."),
        };

    public static RemoveLifecycleResourceOutcome RemovalRefused(BackupCommandError error) => error switch
    {
        ActorDeclined or BackupDestinationGitOwned or BackupPolicyGitOwned => new StaleGitExecution(),
        // The refusal aborted the transaction, so nothing can be recorded; the run needs a new preview.
        BackupNameNotFound or BackupRevisionChanged or BackupUpdateConflict => new DeclarationPreconditionsChanged(),
        BackupDestinationInUse or BackupDestinationCleanupPending or BackupDestinationRegistrationConflict =>
            new DeclarationReadBlocked(Reason(error)),
        _ => throw Unexpected(error),
    };

    private static BackupDeclarationFailure Reason(BackupCommandError error) => error switch
    {
        BackupDestinationNameAlreadyExists => new BackupDeclarationDestinationNameExists(),
        BackupDestinationScopeUnavailable => new BackupDeclarationScopeUnavailable(),
        BackupDestinationRegistrationConflict => new BackupDeclarationRegistrationConflict(),
        BackupDestinationFieldFixed => new BackupDeclarationDestinationIdentityImmutable(),
        BackupDestinationInUse => new BackupDeclarationDestinationInUse(),
        BackupDestinationCleanupPending => new BackupDeclarationDestinationCleanupPending(),
        BackupPolicyNameAlreadyExists => new BackupDeclarationPolicyNameExists(),
        BackupPolicySourceAlreadyBound => new BackupDeclarationSourcePolicyExists(),
        BackupPolicyDestinationUnavailable => new BackupDeclarationDestinationUnavailable(),
        BackupPolicyStopping => new BackupDeclarationPolicyStopping(),
        BackupSourceUnavailable => new BackupDeclarationSourceUnavailable(),
        BackupSourceUnsupported => new BackupDeclarationSourceUnsupported(),
        BackupSourcePlacementUnavailable => new BackupDeclarationSourcePlacementUnavailable(),
        BackupSourceRevisionChanged => new BackupDeclarationSourceRevisionChanged(),
        BackupDestinationPlacementUnavailable => new BackupDeclarationDestinationPlacementUnavailable(),
        BackupRetentionInvalid => new BackupDeclarationRetentionInvalid(),
        // Git does not bind the credential keys with the destination, so it never gets their refusals.
        _ => throw Unexpected(error),
    };

    private static InvalidOperationException Unexpected(BackupCommandError error) => new(
        $"A Git operation does not send a command that is refused with {error.Value!.GetType().Name}.");
}
