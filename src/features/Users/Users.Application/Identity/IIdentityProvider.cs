// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Users.Application.Identity;

public sealed record CreateIdentityUser(
    string Email,
    string? FirstName,
    string? LastName
);

public sealed record IdentityUserCreationFailed;

public sealed record IdentityUserCreated(
    string UserId
);

public union CreateIdentityUserOutcome(IdentityUserCreated, IdentityUserCreationFailed);

public sealed record SendAccountSetupRequest(
    string UserId,
    string RedirectUri
);

public sealed record AccountSetupEmailSent;

/// <summary>The account has a password and a verified email address, or no longer exists.</summary>
public sealed record AccountSetupNotRequired;

public sealed record AccountSetupEmailUnavailable;

public union SendAccountSetupOutcome(
    AccountSetupEmailSent,
    AccountSetupNotRequired,
    AccountSetupEmailUnavailable);

public interface IIdentityProvider
{
    Task<CreateIdentityUserOutcome> CreateUserAsync(CreateIdentityUser user, CancellationToken cancellationToken);

    /// <summary>
    ///     Emails a link for the steps the account still misses: a password, a verified address or both. An
    ///     existing password is never reset.
    /// </summary>
    Task<SendAccountSetupOutcome> SendAccountSetupAsync(
        SendAccountSetupRequest request,
        CancellationToken cancellationToken);

    Task<bool> DeleteUserAsync(string userId, CancellationToken cancellationToken);
}
