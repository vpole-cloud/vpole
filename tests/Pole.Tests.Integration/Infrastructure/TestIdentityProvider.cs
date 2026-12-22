// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Users.Application.Identity;

namespace Pole.Tests.Integration.Infrastructure;

internal sealed class TestIdentityProvider : IIdentityProvider
{
    public Task<CreateIdentityUserOutcome>
        CreateUserAsync(CreateIdentityUser user, CancellationToken cancellationToken) =>
        Task.FromResult<CreateIdentityUserOutcome>(new IdentityUserCreated(Guid.NewGuid().ToString("N")));

    public Task<SendAccountSetupOutcome> SendAccountSetupAsync(
        SendAccountSetupRequest request,
        CancellationToken cancellationToken) =>
        Task.FromResult<SendAccountSetupOutcome>(new AccountSetupEmailSent());

    public Task<bool> DeleteUserAsync(string userId, CancellationToken cancellationToken) => Task.FromResult(true);
}
