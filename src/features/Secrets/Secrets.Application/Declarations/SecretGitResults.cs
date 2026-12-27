// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;

namespace Pole.Features.Secrets.Application.Declarations;

/// <summary>Turns the answer of a command into the result of a Git operation or an approved removal.</summary>
internal static class SecretGitResults
{
    public static GitOperationResult OfSecret(GitOperation operation, MediatorResult<SecretCommandOutcome> sent) => Of(
        operation,
        sent,
        error => new SecretDeclarationRejected(SecretReason(error)));

    public static GitOperationResult OfBinding(GitOperation operation, MediatorResult<SecretCommandOutcome> sent) => Of(
        operation,
        sent,
        error => new SecretBindingDeclarationRejected(BindingReason(error)));

    public static RemoveLifecycleResourceOutcome RemovalRefused(SecretCommandError error) => error switch
    {
        ActorDeclined or SecretGitOwned => new StaleGitExecution(),
        SecretBindingsRemain => new DeclarationReadBlocked(new GitLifecycleDependencyRetained()),
        SecretManagedByProvider => new DeclarationReadBlocked(new GitLifecycleUnsupported()),
        // The refusal aborted the transaction, so nothing can be recorded; the run needs a new preview.
        SecretNameNotFound or SecretBindingNameNotFound or SecretRevisionChanged or SecretUpdateConflict
            or SecretRegistrationUnavailable => new DeclarationPreconditionsChanged(),
        // Only a change that is not a removal has these answers.
        SecretNameAlreadyExists or SecretScopeUnavailable or SecretKeysInUse or SecretDeclaredKeysRequired
            or SecretEncryptionFailed or SecretConsumerUnsupported or SecretConsumerUnavailable
            or SecretBindingSharingDenied or SecretBindingConsumerConflict or SecretBindingNameTaken
            or UnknownSecretBindingKeys or SecretBindingCapacityExceeded
            or SecretBindingKeysInUse => new DeclarationReadBlocked(new GitLifecycleUnsupported()),
    };

    private static GitOperationResult Of(
        GitOperation operation,
        MediatorResult<SecretCommandOutcome> sent,
        Func<SecretCommandError, IDeclarationFailure> reason) => sent switch
    {
        SecretCommandOutcome outcome => outcome switch
        {
            SecretSaved saved => new GitOperationResult(operation.ResourceId, Changed: saved.Changed),
            SecretCommandError error => error switch
            {
                ActorDeclined declined => ((GitActorDeclined)declined).Result,
                SecretGitOwned => new GitOperationResult(operation.ResourceId, new GitDeclarationOwnershipConflict()),
                // The resource disappeared or changed after the plan was made.
                SecretNameNotFound or SecretBindingNameNotFound or SecretRevisionChanged or SecretUpdateConflict =>
                    new GitOperationResult(operation.ResourceId, new DeclarationPreconditionsChanged()),
                _ => new GitOperationResult(operation.ResourceId, reason(error)),
            },
        },
        // The operation's actor covers exactly this command, and the manifest passed the same rules.
        PipelineRejected rejected => throw new InvalidOperationException(
            $"The pipeline refused a command of its own Git operation: {rejected.Reason.GetType().Name}."),
    };

    private static SecretDeclarationError SecretReason(SecretCommandError error) => error switch
    {
        SecretNameAlreadyExists => SecretDeclarationError.ExplicitAdoptionRequired,
        SecretScopeUnavailable => SecretDeclarationError.ResourceScopeUnavailable,
        SecretRegistrationUnavailable => SecretDeclarationError.ResourceRegistrationUnavailable,
        SecretKeysInUse => SecretDeclarationError.SecretKeysInUse,
        SecretManagedByProvider => SecretDeclarationError.ProviderManagedSecret,
        _ => throw Unexpected(error),
    };

    private static SecretBindingDeclarationError BindingReason(SecretCommandError error) => error switch
    {
        SecretBindingSharingDenied => SecretBindingDeclarationError.SecretUnavailable,
        SecretManagedByProvider => SecretBindingDeclarationError.ImmutableBindingChange,
        SecretBindingNameTaken => SecretBindingDeclarationError.BindingNameTaken,
        SecretBindingConsumerConflict => SecretBindingDeclarationError.ExplicitAdoptionRequired,
        UnknownSecretBindingKeys => SecretBindingDeclarationError.SecretKeyUnavailable,
        SecretBindingCapacityExceeded => SecretBindingDeclarationError.SecretBindingLimitReached,
        SecretBindingKeysInUse => SecretBindingDeclarationError.SecretKeysInUse,
        SecretConsumerUnavailable or SecretConsumerUnsupported => SecretBindingDeclarationError.BindingScopeUnavailable,
        _ => throw Unexpected(error),
    };

    private static InvalidOperationException Unexpected(SecretCommandError error) => new(
        $"A Git operation does not send a command that is refused with {error.Value!.GetType().Name}.");
}
