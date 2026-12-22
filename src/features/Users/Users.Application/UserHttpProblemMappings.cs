// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Pole.ASP.Helpers;
using Pole.Features.Users.Application.AccountSetup;
using Pole.Features.Users.Application.Identity;
using Pole.Features.Users.Application.Registration;

namespace Pole.Features.Users.Application;

public static class UserHttpProblemMappings
{
    public static HttpProblem MapUserEmailAlreadyExists(UserEmailAlreadyExists conflict) => new(
        (int)HttpStatusCode.Conflict,
        PoleProblemTypeId.FromCode("users.email.already-exists"),
        "User email already exists",
        "users.email.already-exists",
        null,
        new Dictionary<string, object>
        {
            ["email"] = conflict.Email,
        });

    public static HttpProblem MapIdentityUserCreationFailed(IdentityUserCreationFailed _) => new(
        (int)HttpStatusCode.BadGateway,
        PoleProblemTypeId.FromCode("users.identity-provider.user-creation-failed"),
        "Identity provider rejected user creation",
        "users.identity-provider.user-creation-failed",
        "The identity provider could not create the user.");

    public static HttpProblem MapAccountSetupUserNotFound(AccountSetupUserNotFound error) => new(
        (int)HttpStatusCode.NotFound,
        PoleProblemTypeId.FromCode("users.not-found"),
        "User was not found",
        "users.not-found",
        null,
        new Dictionary<string, object>
        {
            ["userId"] = error.UserId,
        });

    public static HttpProblem MapUserIdentityAlreadyExists(UserIdentityAlreadyExists _) => new(
        (int)HttpStatusCode.Conflict,
        PoleProblemTypeId.FromCode("users.identity.already-exists"),
        "User identity already exists",
        "users.identity.already-exists");
}
