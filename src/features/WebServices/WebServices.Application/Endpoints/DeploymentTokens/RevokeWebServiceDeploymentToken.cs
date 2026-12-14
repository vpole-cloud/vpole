// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.WebServices.Application.Tokens;
using Pole.Database;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Queries;
using Pole.Mediator;
using static Pole.Features.WebServices.Application.Common.WebServiceHttpMappings;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Endpoints.DeploymentTokens;

[RequiresTenantPermission(WebServicesPermissions.DeploymentTokensManage)]
public sealed record RevokeWebServiceDeploymentTokenRequest(
    [FromRoute] string Id,
    [FromRoute] string TokenId,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<RevokeWebServiceDeploymentTokenOutcome>, ITenantResourceOperation<WebService>
{
    string ITenantResourceOperation<WebService>.ResourceId => Id;
}

public union RevokeWebServiceDeploymentTokenOutcome(
    RevokeWebServiceDeploymentTokenResponse,
    WebServiceDeploymentTokenNotFound,
    WebServiceNotFound);

public sealed record RevokeWebServiceDeploymentTokenResponse(
    string Id
);

public sealed class RevokeWebServiceDeploymentTokenHandler(
    LoadWebServiceById loadWebService,
    Tokens.RevokeWebServiceDeploymentTokenOutcome revokeToken,
    AppendTenantAuditRecord appendAuditRecord,
    RunMongoOutcomeTransaction<RevokeWebServiceDeploymentTokenOutcome> runTransaction,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<RevokeWebServiceDeploymentTokenRequest, RevokeWebServiceDeploymentTokenOutcome>
{
    public async Task<RevokeWebServiceDeploymentTokenOutcome> HandleAsync(
        RevokeWebServiceDeploymentTokenRequest request,
        CancellationToken cancellationToken = default)
    {
        var webService = await loadWebService(request.TenantId, request.Id, cancellationToken);
        if (webService is null)
            return new WebServiceNotFound(request.Id);

        var response = new RevokeWebServiceDeploymentTokenResponse(request.TokenId);
        return await runTransaction(
            async (transaction, ct) =>
            {
                var result = await revokeToken(
                    new RevokeWebServiceDeploymentTokenCommand(
                        request.TenantId,
                        request.Id,
                        request.TokenId,
                        request.User.UserId,
                        timeProvider.GetUtcNow().UtcDateTime),
                    transaction.Session,
                    ct);
                if (result is WebServiceDeploymentTokenNotFound missing)
                    return transaction.Abort(missing);

                // Repeating a revocation keeps the original details and records nothing.
                if (result is WebServiceDeploymentTokenRevoked revoked)
                    await appendAuditRecord(
                        WebServiceAudit.Record(
                            webService,
                            WebServiceAudit.DeploymentTokenRevoked,
                            WebServiceAudit.User(request.User),
                            secondary: WebServiceAudit.TokenSubject(revoked.Token)),
                        transaction.Session,
                        ct);

                return transaction.Commit(response);
            },
            cancellationToken);
    }
}

public sealed class RevokeWebServiceDeploymentTokenValidator : AbstractValidator<RevokeWebServiceDeploymentTokenRequest>
{
    public RevokeWebServiceDeploymentTokenValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.TokenId).NotEmpty();
        RuleFor(x => x.TenantId).NotEmpty();
    }
}

public static class RevokeWebServiceDeploymentTokenEndpoint
{
    public static IEndpointRouteBuilder MapRevokeWebServiceDeploymentTokenEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapDelete(
                "/{Id}/deployment-tokens/{TokenId}",
                async (
                    IMediator mediator, [AsParameters] RevokeWebServiceDeploymentTokenRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        RevokeWebServiceDeploymentTokenResponse => Results.NoContent(),
                        WebServiceDeploymentTokenNotFound error => MapError(error),
                        WebServiceNotFound error => MapError(error),
                    });
                })
            .WithName("RevokeWebServiceDeploymentToken")
            .WithAuditActions(WebServiceAudit.DeploymentTokenRevoked)
            .Produces(StatusCodes.Status204NoContent);
        return app;
    }
}
