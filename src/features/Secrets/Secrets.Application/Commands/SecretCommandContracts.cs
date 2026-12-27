// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;
using Pole.Features.Audit.Contracts;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Commands;

/// <summary>The stored version of a Secret that an automation actor accepted.</summary>
public sealed record AcceptedSecretVersion(
    string SecretId,
    long Revision,
    long ReferenceFence
)
{
    internal bool Matches(Secret secret) => this == new AcceptedSecretVersion(
        secret.Id,
        secret.Revision,
        secret.ReferenceFence);
}

public sealed record SecretSaved(
    string SecretId,
    long Revision,
    bool Changed
);

public sealed record SecretNameNotFound(
    string Name
);

public sealed record SecretBindingNameNotFound(
    string Name
);

public sealed record SecretRevisionChanged(
    string SecretId
);

/// <summary>The Secret is no longer the one that an automation actor accepted.</summary>
public sealed record SecretUpdateConflict(
    string SecretId
);

/// <summary>Resources of this kind cannot use a Secret for this purpose.</summary>
public sealed record SecretConsumerUnsupported(
    string Kind
);

/// <summary>The consumer does not exist or runs outside the isolation scope of the Secret.</summary>
public sealed record SecretConsumerUnavailable;

public union SecretCommandError(
    SecretNameNotFound,
    SecretBindingNameNotFound,
    SecretNameAlreadyExists,
    SecretScopeUnavailable,
    SecretRegistrationUnavailable,
    SecretRevisionChanged,
    SecretUpdateConflict,
    SecretManagedByProvider,
    SecretGitOwned,
    SecretBindingsRemain,
    SecretKeysInUse,
    SecretDeclaredKeysRequired,
    SecretEncryptionFailed,
    SecretConsumerUnsupported,
    SecretConsumerUnavailable,
    SecretBindingSharingDenied,
    SecretBindingConsumerConflict,
    SecretBindingNameTaken,
    UnknownSecretBindingKeys,
    SecretBindingCapacityExceeded,
    SecretBindingKeysInUse,
    ActorDeclined);

public union SecretCommandOutcome(SecretSaved, SecretCommandError);
