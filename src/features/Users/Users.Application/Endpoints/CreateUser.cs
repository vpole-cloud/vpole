// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Users.Application.Auditing;
using Pole.Features.Users.Application.Common;
using Pole.Features.Users.Application.Identity;
using Pole.Features.Users.Application.Registration;
using Pole.Features.Users.Domain;
using Pole.Mediator;
using static Pole.Features.Users.Application.UserHttpProblemMappings;

namespace Pole.Features.Users.Application.Endpoints;

public static class CreateUser
{
    public static IEndpointRouteBuilder MapCreateUserEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/",
                async (
                    IMediator mediator, [AsParameters] CreateUserRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        UserDto user => Results.Created($"/api/v1/users/{user.Id}", user),
                        UserEmailAlreadyExists error => MapUserEmailAlreadyExists(error),
                        UserIdentityAlreadyExists error => MapUserIdentityAlreadyExists(error),
                        IdentityUserCreationFailed error => MapIdentityUserCreationFailed(error),
                    });
                })
            .WithName("CreateUser")
            .WithAuditActions(UserAudit.Created)
            .RequireAuthorization(Policy.Admin)
            .Produces<UserDto>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        return app;
    }
}

public sealed record CreateUserRequest(
    [FromBody] CreateUserRequestBody Body,
    CurrentUser User
) : IMediatorRequest<CreateUserOutcome>, IPlatformOperation;

public sealed record CreateUserRequestBody(
    string Email,
    string? FirstName,
    string? LastName
);

public union CreateUserOutcome(
    UserDto,
    UserEmailAlreadyExists,
    UserIdentityAlreadyExists,
    IdentityUserCreationFailed);

public sealed class CreateUserHandler(
    EnsureUserEmailAvailable ensureUserEmailAvailable,
    PersistCreatedUser persistCreatedUser,
    IIdentityProvider identityProvider,
    ILogger<CreateUserHandler> logger,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<CreateUserRequest, CreateUserOutcome>
{
    public async Task<CreateUserOutcome> HandleAsync(
        CreateUserRequest request,
        CancellationToken cancellationToken = default)
    {
        var email = NormalizeEmail(request.Body.Email);
        var available = await ensureUserEmailAvailable(email, cancellationToken);
        if (available is UserEmailAlreadyExists existing)
            return existing;

        var identityUser = await identityProvider.CreateUserAsync(
            new CreateIdentityUser(email, request.Body.FirstName, request.Body.LastName),
            cancellationToken);
        return identityUser switch
        {
            IdentityUserCreated created => await PersistAsync(request, email, created.UserId, cancellationToken),
            IdentityUserCreationFailed error => error,
        };
    }

    private async Task<CreateUserOutcome> PersistAsync(
        CreateUserRequest request,
        string email,
        string keycloakUserId,
        CancellationToken cancellationToken)
    {
        var defaultTenantId = ObjectId.GenerateNewId().ToString();
        var defaultTenantName = CreateDefaultTenantName(email);
        var user = PoleUserFactory.Create(
            id: keycloakUserId,
            email: email,
            firstName: request.Body.FirstName,
            lastName: request.Body.LastName,
            defaultTenantId: defaultTenantId,
            createdAtUtc: timeProvider.GetUtcNow().UtcDateTime);

        PersistCreatedUserOutcome persisted;
        try
        {
            persisted = await persistCreatedUser(
                new PersistCreatedUserRequest(user, defaultTenantName, UserAudit.User(request.User)),
                cancellationToken);
        }
        catch
        {
            await RemoveUnusedIdentityUserAsync(email, keycloakUserId);
            throw;
        }

        return persisted switch
        {
            UserPersisted => user.ToDto(),
            CreateUserPersistenceError error => await CompensateAsync(keycloakUserId, error, cancellationToken),
        };
    }

    private async Task<CreateUserOutcome> CompensateAsync(
        string keycloakUserId,
        CreateUserPersistenceError error,
        CancellationToken cancellationToken)
    {
        await DeleteIdentityUserAsync(keycloakUserId, cancellationToken);
        return error switch
        {
            UserEmailAlreadyExists conflict => conflict,
            UserIdentityAlreadyExists conflict => conflict,
        };
    }

    /// <summary>
    ///     Persistence threw, so the commit may still have succeeded (a cancelled or unacknowledged commit). The
    ///     identity account is removed only when no user holds the email; cleanup failures are logged so the
    ///     persistence exception is the one reported.
    /// </summary>
    private async Task RemoveUnusedIdentityUserAsync(string email, string keycloakUserId)
    {
        try
        {
            if (await ensureUserEmailAvailable(email, CancellationToken.None) is UserEmailAvailable)
                await DeleteIdentityUserAsync(keycloakUserId, CancellationToken.None);
            else
                logger.LogWarning(
                    "Kept Keycloak user {UserId}: its Pole user was committed although persistence failed.",
                    keycloakUserId);
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Failed to remove Keycloak user {UserId} after Mongo user creation failed.",
                keycloakUserId);
        }
    }

    private async Task DeleteIdentityUserAsync(string keycloakUserId, CancellationToken cancellationToken)
    {
        var cleanupSucceeded = await identityProvider.DeleteUserAsync(keycloakUserId, cancellationToken);
        if (!cleanupSucceeded)
            logger.LogError(
                "Failed to delete Keycloak user {UserId} after Mongo user creation rollback.",
                keycloakUserId);
    }

    private static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    private static string CreateDefaultTenantName(string email)
    {
        var name = $"{email} personal";
        return name.Length <= 80 ? name : name[..80];
    }
}

public sealed class CreateUserValidator : AbstractValidator<CreateUserRequest>
{
    public CreateUserValidator()
    {
        RuleFor(x => x.Body.Email).NotEmpty().EmailAddress().MaximumLength(254);
        RuleFor(x => x.Body.FirstName).MaximumLength(80);
        RuleFor(x => x.Body.LastName).MaximumLength(80);
    }
}
