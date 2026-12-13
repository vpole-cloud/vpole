// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;

namespace Pole.Features.Secrets.Application;

public static class SecretHttpMappings
{
    public static HttpProblem MapGitOwned(SecretGitOwned _) => Problem(
        409,
        "secrets.git-owned",
        "Edit the desired configuration in its managing Git source");

    public static HttpProblem MapManagedByProvider(SecretManagedByProvider _) => Problem(
        409,
        "secrets.managed-by-provider",
        "Change the managed credential through its owning resource");

    /// <summary>Uses the standard permission refusal, so clients handle it like a declared permission.</summary>
    public static HttpProblem MapManagedBindingForbidden(SecretManagedBindingForbidden _) => new(
        403,
        PoleProblemTypeId.FromCode("tenant.authorization.permission-required"),
        "Tenant permission required",
        "tenant.authorization.permission-required",
        "Binding a provider-managed credential to another consumer requires an administrator.",
        new Dictionary<string, object>
        {
            ["permission"] = SecretsPermissions.ManagedBindingsWrite,
        });

    public static HttpProblem MapMissing(SecretMissing _) => Problem(404, "secrets.not-found", "Secret not found");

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

    public static HttpProblem MapVersionConflict(SecretVersionConflict _) => Problem(
        409,
        "secrets.version-conflict",
        "Secret version changed; reload before rotating");

    public static HttpProblem MapMappedKeysRequired(SecretMappedKeysRequired _) => Problem(
        409,
        "secrets.mapped-keys-required",
        "Rotation must retain keys used by bindings");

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

    public static HttpProblem MapBindingsRemain(SecretBindingsRemain _) => Problem(
        409,
        "secrets.bindings-remain",
        "Detach Secret bindings before deletion");

    private static HttpProblem Problem(
        int status,
        string code,
        string title) => new(status, PoleProblemTypeId.FromCode(code), title, code);
}
