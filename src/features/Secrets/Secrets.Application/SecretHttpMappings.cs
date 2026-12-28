// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Secrets;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application;

public static class SecretHttpMappings
{
    /// <summary>The same code and title the Mediator returns for a Secret outside the caller's read scope.</summary>
    public static HttpProblem MapMissing(SecretMissing _) => Problem(
        404,
        SecretGroupLocator.NotFound.Code,
        SecretGroupLocator.NotFound.Title);

    public static HttpProblem MapNameAlreadyExists(SecretNameAlreadyExists _) => Problem(
        409,
        "secrets.name-already-exists",
        "Secret name already exists in this tenant");

    public static HttpProblem MapReferenceRejected(SecretReferenceRejected _) => Problem(
        422,
        "secrets.reference-rejected",
        "Secret reference is unavailable or outside its scope");

    public static HttpProblem MapEncryptionFailed(SecretEncryptionFailed _) => Problem(
        503,
        "secrets.encryption-unavailable",
        "Secret encryption unavailable");

    public static HttpProblem MapBindingLimitReached(SecretBindingLimitReached _) => Problem(
        409,
        "secrets.binding-limit-reached",
        "Secret binding limit reached");

    public static HttpProblem MapConsumerAlreadyBound(SecretConsumerAlreadyBound _) => Problem(
        409,
        "secrets.consumer-already-bound",
        "Consumer already has a binding to this Secret");

    public static HttpProblem MapUnknownKeys(SecretUnknownKeys _) => Problem(
        409,
        "secrets.unknown-keys",
        "Binding references unknown Secret keys");

    /// <summary>Values without the version that they replace.</summary>
    public static HttpProblem VersionRequired { get; } = Problem(
        428,
        "secrets.version-required",
        "Name the version of the Secret that the values replace");

    /// <summary>No problem contains a value. Keys and bindings are named, so that the user can correct the request.</summary>
    public static HttpProblem MapCommandError(SecretCommandError error) => error switch
    {
        SecretNameNotFound missing => Problem(
            404,
            SecretGroupLocator.NotFound.Code,
            SecretGroupLocator.NotFound.Title,
            ("resourceName", missing.Name)),
        SecretBindingNameNotFound missing => Problem(
            404,
            "secrets.binding-not-found",
            "The Secret has no binding with this name",
            ("bindingName", missing.Name)),
        SecretNameAlreadyExists taken => MapNameAlreadyExists(taken),
        SecretScopeUnavailable => Problem(
            422,
            "secrets.scope-unavailable",
            "Resource group or isolation scope is unavailable"),
        SecretRegistrationUnavailable => Problem(
            409,
            "secrets.registration-unavailable",
            "The resource group does not accept this change now"),
        SecretRevisionChanged => Problem(412, "secrets.version-changed", "Secret changed after you read it"),
        SecretUpdateConflict => Problem(409, "secrets.update-conflict", "Secret changed at the same time"),
        SecretManagedByProvider => Problem(
            409,
            "secrets.managed-by-provider",
            "Change the managed credential through its owning resource"),
        SecretGitOwned => Problem(
            409,
            "secrets.git-owned",
            "Edit the desired configuration in its managing Git source"),
        SecretBindingsRemain => Problem(
            409,
            "secrets.bindings-remain",
            "Remove the bindings of the Secret before you delete it"),
        SecretKeysInUse inUse => Problem(
            409,
            "secrets.mapped-keys-required",
            "Keep the keys that bindings use",
            ("uses", inUse.Uses.Select(use => new SecretKeyUseDto(use.Key, use.Binding)).ToArray())),
        SecretDeclaredKeysRequired => Problem(
            409,
            "secrets.declared-keys-required",
            "Give values for exactly the keys that the Git source declares"),
        SecretEncryptionFailed failed => MapEncryptionFailed(failed),
        SecretConsumerUnsupported => Problem(
            422,
            "secrets.consumer-unsupported",
            "This kind of resource cannot use a Secret"),
        SecretConsumerUnavailable => Problem(
            422,
            "secrets.consumer-unavailable",
            "The resource is unavailable or in another resource group"),
        SecretBindingSharingDenied => Problem(
            409,
            "secrets.sharing-denied",
            "Only its owning resource can use this credential"),
        SecretBindingConsumerConflict => MapConsumerAlreadyBound(new SecretConsumerAlreadyBound()),
        SecretBindingNameTaken => Problem(409, "secrets.binding-name-taken", "Another binding has this name"),
        UnknownSecretBindingKeys unknown => Problem(
            409,
            "secrets.unknown-keys",
            "Binding references unknown Secret keys",
            ("keys", unknown.Keys.ToArray())),
        SecretBindingCapacityExceeded => MapBindingLimitReached(new SecretBindingLimitReached()),
        SecretBindingKeysInUse inUse => Problem(
            409,
            "secrets.keys-in-use",
            "A running workload uses these keys",
            ("keys", inUse.Keys.ToArray())),
        ActorDeclined declined => ActorHttpProblemMappings.MapActorDeclined(declined),
    };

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

public sealed record SecretKeyUseDto(
    string Key,
    string Binding
);

/// <summary>What a change of a Secret answers. A read returns the current state and its ETag.</summary>
public sealed record SavedSecretResponse(
    string Id,
    long Revision
)
{
    public static SavedSecretResponse From(SecretSaved saved) => new(saved.SecretId, saved.Revision);
}
