// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Application.Common;
using Pole.Features.Tenants.Application.Invitations;
using Pole.Features.Tenants.Application.Members;
using Pole.Features.Tenants.Domain;
using Pole.Mediator;
using static Pole.Features.Tenants.Application.TenantMemberAuthorizationHttpProblemMappings;

namespace Pole.Features.Tenants.Application.Endpoints;

/// <summary>
///     Restores an Owner to a tenant that has none reachable. The platform administrator gains no tenant access:
///     a current member with the email is promoted, anyone else receives an Owner invitation, which replaces
///     one still pending for the email.
/// </summary>
public static class RecoverTenantOwnerEndpoint
{
    public static IEndpointRouteBuilder MapRecoverTenantOwnerEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/{TenantId}/owner-recovery",
                async (
                    IMediator mediator, [AsParameters] RecoverTenantOwnerRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        TenantOwnerRecoveryDto recovery => Results.Ok(recovery),
                        TenantNotFound error => MapTenantNotFound(error),
                        OwnerRecoverySelfTarget error => MapSelfTarget(error),
                        InvitationRevisionConflict error => InvitationHttpProblems.RevisionConflict(error),
                        InvitationEncryptionUnavailable error => InvitationHttpProblems.EncryptionUnavailable(error),
                    });
                })
            .WithName("RecoverTenantOwner")
            .WithAuditActions(TenantAudit.OwnerRecovered)
            .RequireAuthorization(Policy.Admin)
            .Produces<TenantOwnerRecoveryDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        return app;
    }

    /// <summary>A well-formed request that the caller's own identity makes inadmissible, like other domain rejections.</summary>
    private static HttpProblem MapSelfTarget(OwnerRecoverySelfTarget target) => new(
        StatusCodes.Status422UnprocessableEntity,
        PoleProblemTypeId.FromCode(OwnerRecoverySelfTarget.Code),
        "Owner recovery cannot target yourself",
        OwnerRecoverySelfTarget.Code,
        "Owner recovery restores someone else. An administrator who needs access is invited by an Owner.",
        new Dictionary<string, object> { ["tenantId"] = target.TenantId });
}

public sealed record RecoverTenantOwnerRequest(
    [FromRoute] string TenantId,
    [FromBody] RecoverTenantOwnerBody Body,
    CurrentUser User
) : IMediatorRequest<RecoverTenantOwnerOutcome>, IPlatformTenantOperation;

public sealed record RecoverTenantOwnerBody(
    string Email,
    string Reason
);

public enum TenantOwnerRecoveryResult { Promoted, AlreadyOwner, Invited }

/// <summary>
///     What the recovery did: the promoted or unchanged member, or the pending Owner invitation.
///     <see cref="ReplacedInvitation" /> tells that an invitation still pending for the email was replaced, so
///     its earlier link no longer works.
/// </summary>
public sealed record TenantOwnerRecoveryDto(
    string TenantId,
    string Email,
    TenantOwnerRecoveryResult Result,
    string? MemberId,
    string? InvitationId,
    DateTime? InvitationExpiresAtUtc,
    bool ReplacedInvitation
)
{
    public static TenantOwnerRecoveryDto Promoted(
        string tenantId,
        string email,
        TenantMember member) => new(tenantId, email, TenantOwnerRecoveryResult.Promoted, member.Id, null, null, false);

    public static TenantOwnerRecoveryDto AlreadyOwner(
        string tenantId,
        string email,
        TenantMember member) => new(
        tenantId,
        email,
        TenantOwnerRecoveryResult.AlreadyOwner,
        member.Id,
        null,
        null,
        false);

    public static TenantOwnerRecoveryDto Invited(TenantInvitation invitation, bool replacedInvitation) => new(
        invitation.TenantId,
        invitation.Email,
        TenantOwnerRecoveryResult.Invited,
        null,
        invitation.Id,
        invitation.ExpiresAtUtc,
        replacedInvitation);
}

/// <summary>The email is the calling administrator's own, from their token or their membership in the tenant.</summary>
public sealed record OwnerRecoverySelfTarget(
    string TenantId
)
{
    public const string Code = "tenants.owner-recovery.self-target";
}

public union RecoverTenantOwnerOutcome(
    TenantOwnerRecoveryDto,
    TenantNotFound,
    OwnerRecoverySelfTarget,
    InvitationRevisionConflict,
    InvitationEncryptionUnavailable);

public sealed class RecoverTenantOwnerValidator : AbstractValidator<RecoverTenantOwnerRequest>
{
    public const int MaximumReasonLength = 500;

    public RecoverTenantOwnerValidator()
    {
        RuleFor(request => request.TenantId).RouteObjectId();
        RuleFor(request => request.Body.Email).NotEmpty().EmailAddress().MaximumLength(254);
        RuleFor(request => request.Body.Reason)
            .Must(reason => !string.IsNullOrWhiteSpace(reason))
            .WithMessage("A reason is required.")
            .Must(reason => reason is null || reason.Trim().Length <= MaximumReasonLength)
            .WithMessage($"The reason must be at most {MaximumReasonLength} characters.")
            .Must(reason => reason is null || !reason.Any(char.IsControl))
            .WithMessage("The reason must be a single line of text.");
    }
}

public sealed class RecoverTenantOwnerHandler(
    PersistTenantOwnerRecovery persist
) : IMediatorOutcomeHandler<RecoverTenantOwnerRequest, RecoverTenantOwnerOutcome>
{
    public Task<RecoverTenantOwnerOutcome> HandleAsync(
        RecoverTenantOwnerRequest request,
        CancellationToken cancellationToken = default) => persist(
        new RecoverTenantOwner(
            request.TenantId,
            request.Body.Email,
            request.Body.Reason.Trim(),
            request.User.UserId,
            request.User.Email,
            TenantAudit.User(request.User)),
        cancellationToken);
}
