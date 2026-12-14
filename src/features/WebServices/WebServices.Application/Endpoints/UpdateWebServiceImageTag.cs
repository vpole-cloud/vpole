// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Application.Releases;
using Pole.Features.WebServices.Application.Tokens;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using static Pole.Features.WebServices.Application.Common.WebServiceHttpMappings;

namespace Pole.Features.WebServices.Application.Endpoints;

public static class UpdateWebServiceImageTag
{
    public static IEndpointRouteBuilder MapUpdateWebServiceImageTagEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPatch(
                "/{Id}/image-tag",
                async (
                    IMediator mediator, [AsParameters] UpdateWebServiceImageTagRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        UpdateWebServiceImageTagResponse response => Results.Accepted(value: response),
                        UpdateWebServiceImageTagError error => MapError(error),
                    });
                })
            .WithName("UpdateWebServiceImageTag")
            .WithAuditActions(WebServiceAudit.ImageTagChanged)
            .AllowAnonymous()
            .WithMetadata(new TenantCredentialMetadata(WebServiceDeploymentTokenFactory.RawTokenPrefix))
            .Produces<UpdateWebServiceImageTagResponse>(StatusCodes.Status202Accepted);

        return app;
    }
}

public sealed record UpdateWebServiceImageTagRequest(
    [FromRoute] string Id,
    [FromBody] UpdateWebServiceImageTagRequestBody Body,
    [FromTenantHeader] string? TenantId = null,
    [FromHeader(Name = "Authorization")] string? Authorization = null,
    [FromClaim(Claims.UserId)] ClaimValue<string?> ActorUserId = default,
    [FromClaim(Claims.Email)] ClaimValue<string?> ActorEmail = default
) : IMediatorRequest<UpdateWebServiceImageTagOutcome>, ICredentialOperation;

public sealed record UpdateWebServiceImageTagRequestBody(
    string Tag,
    string Source,
    string? CommitSha = null,
    string? BuildUrl = null,
    string? ImageDigest = null
);

public sealed record UpdateWebServiceImageTagResponse(
    string Id,
    long ResourceRevision,
    string ReleaseId,
    string Tag,
    IReadOnlyList<PlacementSummaryDto> Deployments
);

public union UpdateWebServiceImageTagOutcome(UpdateWebServiceImageTagResponse, UpdateWebServiceImageTagError);

public sealed class UpdateWebServiceImageTagHandler(
    LoadWebServiceById loadWebServiceById,
    LoadVisibleWebServiceById loadVisibleWebService,
    LoadWebServiceDeploymentTokenByHash loadDeploymentTokenByHash,
    PersistUpdatedWebServiceOutcome persistUpdatedWebService,
    PersistCurrentWebServiceRelease persistCurrentWebServiceRelease,
    TouchWebServiceDeploymentToken touchDeploymentToken,
    RunMongoOutcomeTransaction<UpdateWebServiceImageTagOutcome> runMongoTransaction,
    AppendTenantAuditRecord appendAuditRecord,
    ITenantContextAccessor tenantContextAccessor,
    ITenantPermissionEvaluator permissions,
    LoadResourceDeploymentSet loadResourceDeploymentSet,
    RequestResourceDeploymentSetApply requestResourceDeploymentSetApply,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<UpdateWebServiceImageTagRequest, UpdateWebServiceImageTagOutcome>
{
    public async Task<UpdateWebServiceImageTagOutcome> HandleAsync(
        UpdateWebServiceImageTagRequest request,
        CancellationToken cancellationToken = default)
    {
        var authorizationResult = await AuthorizeAsync(request, cancellationToken);
        if (authorizationResult is WebServiceImageTagAuthorizationError authorizationError)
            return Error(new WebServiceImageTagStateError(authorizationError));

        var authorization = (ImageTagUpdateAuthorization)authorizationResult.Value;
        var loaded = await LoadAsync(request, authorization, cancellationToken);
        if (loaded is WebServiceNotFound notFound)
            return Error(new WebServiceImageTagStateError(notFound));
        if (loaded is ResourceGroupPermissionRequired denied)
            return Error(new WebServiceImageTagStateError(denied));

        var webService = (WebService)loaded.Value;
        if (webService.Lifecycle is not ActiveWebServiceLifecycle)
            return Error(new WebServiceImageTagStateError(new WebServiceUpdateUnavailable(webService.Id)));

        if (webService.Spec.Image is not ImageInfo directImage)
            return Error(new WebServiceImageTagStateError(new WebServiceUpdateUnavailable(webService.Id)));

        var deploymentInventory = await loadResourceDeploymentSet(
            new LoadResourceDeploymentSetRequest(
                TenantId: webService.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: webService.Id),
            cancellationToken: cancellationToken);
        var deployments = deploymentInventory.Where(WebServiceDeploymentWorkflow.IsDesiredPlacement).ToArray();
        if (deployments.Length == 0)
            return Error(new WebServiceImageTagStateError(new WebServiceHasNoActiveDeployments(webService.Id)));

        return await runMongoTransaction(
            async (transaction, ct) =>
            {
                var nextSpec = webService.Spec with
                {
                    Image = directImage with
                    {
                        Tag = request.Body.Tag,
                    },
                };
                var updatedWebService = webService.UpdateDesiredState(nextSpec, webService.Tags);
                var applied = await requestResourceDeploymentSetApply(
                    new ResourceDeploymentSetApplyRequest(
                        webService.TenantId,
                        WebServiceResourceDeployment.ResourceType,
                        webService.Id,
                        updatedWebService.ActiveRevision,
                        deployments.Select(deployment => WebServiceDeploymentWorkflow.ToSetApplyItem(deployment))
                            .ToArray()),
                    transaction.Session,
                    ct);
                if (applied is ResourceDeploymentMutationError applyFailure)
                    return transaction.Abort(Error(new UpdateWebServiceImageTagError(applyFailure)));
                var updatedDeployments = ((MutatedResourceDeployments)applied.Value).Placements;

                var persisted = await persistUpdatedWebService(
                    transaction.Session,
                    webService,
                    updatedWebService,
                    updatedWebService.ToUpdatedEvent(
                        WebServiceDeploymentWorkflow.ToEventDeployments(updatedDeployments)),
                    ct);
                if (persisted is WebServiceUpdateConflict persistenceError)
                    return transaction.Abort(Error(new UpdateWebServiceImageTagError(persistenceError)));
                if (persisted is WebServiceConnectionConflict connectionConflict)
                    return transaction.Abort(Error(new UpdateWebServiceImageTagError(connectionConflict)));
                if (persisted is WebServiceDependencyUnavailable dependencyUnavailable)
                    return transaction.Abort(Error(new UpdateWebServiceImageTagError(dependencyUnavailable)));

                await appendAuditRecord(
                    WebServiceAudit.Record(
                        updatedWebService,
                        WebServiceAudit.ImageTagChanged,
                        authorization.Actor,
                        [AuditChange.WithValues(WebServiceAudit.ImageTagField, directImage.Tag, request.Body.Tag)]),
                    transaction.Session,
                    ct);

                if (authorization.DeploymentTokenId is not null)
                    await touchDeploymentToken(
                        transaction.Session,
                        authorization.TenantId,
                        webService.Id,
                        authorization.DeploymentTokenId,
                        timeProvider.GetUtcNow().UtcDateTime,
                        request.Body.Source,
                        ct);

                var release = WebServiceReleaseFactory.CreatePending(
                    webService.TenantId,
                    webService.Id,
                    updatedWebService.ActiveRevision,
                    WebServiceReleaseAction.ImageTagUpdate,
                    authorization.ActorUserId,
                    authorization.ActorEmail,
                    nextSpec,
                    WebServiceDeploymentWorkflow.ToReleaseDeployments(updatedDeployments),
                    traceId: null,
                    correlationId: null,
                    new WebServiceReleaseFactory.CreateOptions(
                        ObjectId.GenerateNewId().ToString(),
                        timeProvider.GetUtcNow().UtcDateTime),
                    updatedWebService.Exposure,
                    new ExternalImageTagUpdateProvenance(
                        request.Body.Source,
                        request.Body.CommitSha,
                        request.Body.BuildUrl,
                        request.Body.ImageDigest,
                        directImage.Tag,
                        request.Body.Tag,
                        authorization.ActorType,
                        authorization.DeploymentTokenId,
                        authorization.DeploymentTokenName));
                await persistCurrentWebServiceRelease(transaction.Session, release, ct);
                return transaction.Commit(
                    new UpdateWebServiceImageTagOutcome(
                        new UpdateWebServiceImageTagResponse(
                            webService.Id,
                            updatedWebService.ActiveRevision,
                            release.Id,
                            request.Body.Tag,
                            updatedDeployments)));
            },
            cancellationToken);
    }

    // A deployment token is bound to one service and authorizes itself; a signed-in user acts through
    // their read scope and needs the write permission in the service's group.
    private async Task<WebServiceAccessOutcome> LoadAsync(
        UpdateWebServiceImageTagRequest request,
        ImageTagUpdateAuthorization authorization,
        CancellationToken cancellationToken)
    {
        if (authorization.DeploymentTokenId is null)
            return await loadVisibleWebService.AuthorizeAsync(
                permissions,
                request.Id,
                WebServicesPermissions.Write,
                cancellationToken);

        var webService = await loadWebServiceById(authorization.TenantId, request.Id, cancellationToken);
        return webService is null ? new WebServiceNotFound(request.Id) : webService;
    }

    private async Task<ImageTagAuthorizationOutcome> AuthorizeAsync(
        UpdateWebServiceImageTagRequest request,
        CancellationToken cancellationToken)
    {
        var bearerToken = ExtractBearerToken(request.Authorization);
        if (WebServiceDeploymentTokenFactory.IsRawDeploymentToken(bearerToken))
            return await AuthorizeDeploymentTokenAsync(request, bearerToken!, cancellationToken);

        var tenantContext = tenantContextAccessor.Current;
        if (tenantContext is null)
            return new WebServiceImageTagAuthorizationError(new WebServiceImageTagUnauthorized());

        if (!permissions.Has(WebServicesPermissions.Write))
            return new WebServiceImageTagAuthorizationError(new WebServiceImageTagForbidden());

        // A tenant context without a user identity cannot be attributed in the audit log.
        if (string.IsNullOrWhiteSpace(request.ActorUserId.Value))
            return new WebServiceImageTagAuthorizationError(new WebServiceImageTagUnauthorized());

        var user = new CurrentUser(
            request.ActorUserId.Value,
            string.IsNullOrWhiteSpace(request.ActorEmail.Value) ? null : request.ActorEmail.Value);
        return new ImageTagUpdateAuthorization(
            tenantContext.TenantId,
            "User",
            user.UserId,
            user.Email,
            DeploymentTokenId: null,
            DeploymentTokenName: null,
            WebServiceAudit.User(user));
    }

    private async Task<ImageTagAuthorizationOutcome> AuthorizeDeploymentTokenAsync(
        UpdateWebServiceImageTagRequest request,
        string rawToken,
        CancellationToken cancellationToken)
    {
        var tokenHash = WebServiceDeploymentTokenFactory.Hash(rawToken);
        var token = await loadDeploymentTokenByHash(tokenHash, cancellationToken);

        if (token is null || token.RevokedAtUtc is not null)
            return new WebServiceImageTagAuthorizationError(new WebServiceImageTagUnauthorized());

        if (token.WebServiceId != request.Id)
            return new WebServiceImageTagAuthorizationError(new WebServiceImageTagForbidden());

        if (!string.IsNullOrWhiteSpace(request.TenantId) && !string.Equals(
                request.TenantId,
                token.TenantId,
                StringComparison.Ordinal))
            return new WebServiceImageTagAuthorizationError(new WebServiceImageTagForbidden());

        if (!token.AllowedOperations.Contains(WebServiceDeploymentTokenOperations.UpdateImageTag))
            return new WebServiceImageTagAuthorizationError(new WebServiceImageTagForbidden());

        return new ImageTagUpdateAuthorization(
            token.TenantId,
            "DeploymentToken",
            ActorUserId: null,
            ActorEmail: null,
            token.Id,
            token.Name,
            WebServiceAudit.DeploymentToken(token.Id, token.Name));
    }

    private static string? ExtractBearerToken(string? authorizationHeader)
    {
        const string prefix = "Bearer ";
        return authorizationHeader?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true
            ? authorizationHeader[prefix.Length..].Trim()
            : null;
    }

    private static UpdateWebServiceImageTagOutcome Error(UpdateWebServiceImageTagError error) => new(error);

    private sealed record ImageTagUpdateAuthorization(
        string TenantId,
        string ActorType,
        string? ActorUserId,
        string? ActorEmail,
        string? DeploymentTokenId,
        string? DeploymentTokenName,
        AuditActor Actor
    );

    private union ImageTagAuthorizationOutcome(ImageTagUpdateAuthorization, WebServiceImageTagAuthorizationError);
}

public sealed class UpdateWebServiceImageTagValidator : AbstractValidator<UpdateWebServiceImageTagRequest>
{
    public UpdateWebServiceImageTagValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.Body.Tag)
            .NotEmpty()
            .MaximumLength(100)
            .Matches("^[A-Za-z0-9_][A-Za-z0-9_.-]*$")
            .WithMessage(
                "Image tag must start with a letter, number, or underscore and contain only letters, numbers, underscores, periods, or dashes.");
        RuleFor(x => x.Body.Source).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Body.CommitSha)
            .Matches("^[a-fA-F0-9]{7,64}$")
            .When(x => !string.IsNullOrWhiteSpace(x.Body.CommitSha))
            .WithMessage("Commit SHA must be a 7 to 64 character hexadecimal value.");
        RuleFor(x => x.Body.BuildUrl)
            .MaximumLength(2048)
            .Must(url => string.IsNullOrWhiteSpace(url) || Uri.TryCreate(url, UriKind.Absolute, out _))
            .WithMessage("Build URL must be an absolute URL.");
        RuleFor(x => x.Body.ImageDigest).MaximumLength(255);
    }
}
