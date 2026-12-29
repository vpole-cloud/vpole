// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Backups.Application.Archives;
using Pole.Features.Backups.Application.Commands;
using Pole.Features.Backups.Application.Destinations;
using Pole.Features.Backups.Application.Policies;
using Pole.Features.Backups.Contracts;
using Pole.Features.GitOps.Contracts;
using static Pole.Features.Backups.Application.Common.BackupDestinationHttpMappings;
using static Pole.Features.Backups.Application.Common.BackupPolicyHttpMappings;

namespace Pole.Features.Backups.Application.Common;

public static class BackupCommandHttpMappings
{
    /// <summary>No problem contains a credential. Fields, keys and resources are named, so that the user can correct them.</summary>
    public static HttpProblem MapCommandError(BackupCommandError error) => error switch
    {
        BackupNameNotFound missing => MapNameNotFound(missing),
        BackupRevisionChanged => Problem(
            412,
            "backups.version-changed",
            "The backup configuration changed after you read it"),
        BackupUpdateConflict => Problem(
            409,
            "backups.update-conflict",
            "The backup configuration changed at the same time"),
        BackupDestinationNameAlreadyExists taken => MapDestinationNameExists(taken),
        BackupDestinationScopeUnavailable unavailable => MapDestinationScopeUnavailable(unavailable),
        BackupDestinationRegistrationConflict conflict => MapDestinationRegistrationConflict(conflict),
        BackupDestinationCredentialGrantDenied denied => MapDestinationCredentialGrantDenied(denied),
        BackupCredentialKeysMissing missing => Problem(
            422,
            "backups.credential-keys-missing",
            "The Secret has no value for these keys",
            ("keys", missing.Keys.ToArray())),
        BackupDestinationFieldFixed changed => Problem(
            422,
            "backups.destination-field-fixed",
            "This field of a backup destination cannot change",
            ("field", changed.Field)),
        BackupDestinationInUse used => MapDestinationInUse(used),
        BackupDestinationCleanupPending pending => MapDestinationCleanupPending(pending),
        BackupDestinationGitOwned owned => MapDestinationGitOwned(owned),
        BackupPolicyNameAlreadyExists taken => MapPolicyNameExists(taken),
        BackupPolicySourceAlreadyBound bound => MapPolicySourceBound(bound),
        BackupPolicyDestinationUnavailable unavailable => MapDestinationUnavailable(unavailable),
        BackupPolicyStopping stopping => MapPolicyStopping(stopping),
        BackupPolicyGitOwned owned => MapPolicyGitOwned(owned),
        BackupSourceUnavailable unavailable => MapSourceUnavailable(unavailable),
        BackupSourceUnsupported unsupported => MapSourceUnsupported(unsupported),
        BackupSourcePlacementUnavailable unavailable => MapSourcePlacementUnavailable(unavailable),
        BackupSourceRevisionChanged changed => MapSourceRevisionChanged(changed),
        BackupDestinationPlacementUnavailable unavailable => MapDestinationPlacementUnavailable(unavailable),
        BackupRetentionInvalid invalid => MapRetentionInvalid(invalid),
        ActorDeclined declined => ActorHttpProblemMappings.MapActorDeclined(declined),
    };

    /// <summary>The same code and title the Mediator returns for a resource outside the caller's read scope.</summary>
    private static HttpProblem MapNameNotFound(BackupNameNotFound missing)
    {
        var notFound = missing.Kind == BackupDeclarationKinds.Destination
            ? BackupDestinationGroupLocator.NotFound
            : BackupPolicyGroupLocator.NotFound;
        return Problem(404, notFound.Code, notFound.Title, ("resourceName", missing.Name));
    }

    private static HttpProblem Problem(
        int status,
        string code,
        string title,
        params (string Name, object Value)[] details) => new(
        status,
        PoleProblemTypeId.FromCode(code),
        title,
        code,
        extensions: details.ToDictionary(detail => detail.Name, detail => detail.Value));
}

/// <summary>What a change of a destination or a policy answers. A read returns the current state and its ETag.</summary>
public sealed record SavedBackupResponse(
    string Id,
    long Revision
)
{
    public static SavedBackupResponse From(BackupSaved saved) => new(saved.Id, saved.Revision);
}
