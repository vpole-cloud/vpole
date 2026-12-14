// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Tokens;
using Pole.Features.WebServices.Domain;
using Pole.Database;
using Pole.Features.WebServices.Application.Queries;
using Pole.Mediator;
using static Pole.Features.WebServices.Application.Common.WebServiceHttpMappings;

namespace Pole.Features.WebServices.Application.Endpoints.DeploymentTokens;

[RequiresTenantPermission(WebServicesPermissions.DeploymentTokensManage)]
public sealed record CreateWebServiceDeploymentTokenRequest(
    [FromRoute] string Id,
    [FromBody] CreateWebServiceDeploymentTokenRequestBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<CreateWebServiceDeploymentTokenOutcome>, ITenantResourceOperation<WebService>
{
    string ITenantResourceOperation<WebService>.ResourceId => Id;
}

public union CreateWebServiceDeploymentTokenOutcome(CreateWebServiceDeploymentTokenResponse, WebServiceNotFound);

public sealed record CreateWebServiceDeploymentTokenRequestBody(
    string Name
);

public sealed class CreateWebServiceDeploymentTokenHandler(
    LoadWebServiceById loadWebService,
    PersistIssuedWebServiceDeploymentToken persistIssuedToken,
    AppendTenantAuditRecord appendAuditRecord,
    RunMongoOutcomeTransaction<CreateWebServiceDeploymentTokenOutcome> runTransaction
) : IMediatorOutcomeHandler<CreateWebServiceDeploymentTokenRequest, CreateWebServiceDeploymentTokenOutcome>
{
    public async Task<CreateWebServiceDeploymentTokenOutcome> HandleAsync(
        CreateWebServiceDeploymentTokenRequest request,
        CancellationToken cancellationToken = default)
    {
        var webService = await loadWebService(request.TenantId, request.Id, cancellationToken);
        if (webService is null)
            return new WebServiceNotFound(request.Id);

        var issuedToken = WebServiceDeploymentTokenFactory.Issue(
            request.TenantId,
            request.Id,
            request.Body.Name.Trim(),
            request.User.UserId,
            request.User.Email,
            WebServiceDeploymentTokenFactory.DefaultOptions);
        var token = issuedToken.Token;

        // The raw token leaves the server only after the token and its audit record commit.
        return await runTransaction(
            async (transaction, ct) =>
            {
                await persistIssuedToken(token, transaction.Session, ct);
                await appendAuditRecord(
                    WebServiceAudit.Record(
                        webService,
                        WebServiceAudit.DeploymentTokenCreated,
                        WebServiceAudit.User(request.User),
                        [AuditChange.WithValues(WebServiceAudit.TokenNameField, null, token.Name)],
                        WebServiceAudit.TokenSubject(token)),
                    transaction.Session,
                    ct);
                return transaction.Commit(
                    new CreateWebServiceDeploymentTokenOutcome(
                        new CreateWebServiceDeploymentTokenResponse(token.ToDto(), issuedToken.RawToken)));
            },
            cancellationToken);
    }
}

public sealed class CreateWebServiceDeploymentTokenValidator : AbstractValidator<CreateWebServiceDeploymentTokenRequest>
{
    public CreateWebServiceDeploymentTokenValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.Body.Name).NotEmpty().MaximumLength(100);
    }
}

public static class CreateWebServiceDeploymentTokenEndpoint
{
    public static IEndpointRouteBuilder MapCreateWebServiceDeploymentTokenEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/{Id}/deployment-tokens",
                async (
                    IMediator mediator, [AsParameters] CreateWebServiceDeploymentTokenRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        CreateWebServiceDeploymentTokenResponse response => Results.Created(
                            $"/api/v1/web-services/{request.Id}/deployment-tokens/{response.Token.Id}",
                            response),
                        WebServiceNotFound error => MapError(error),
                    });
                })
            .WithName("CreateWebServiceDeploymentToken")
            .WithAuditActions(WebServiceAudit.DeploymentTokenCreated)
            .Produces<CreateWebServiceDeploymentTokenResponse>(StatusCodes.Status201Created);
        return app;
    }
}
