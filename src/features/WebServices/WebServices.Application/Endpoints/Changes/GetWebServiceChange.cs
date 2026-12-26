// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.WebServices.Application.Changes;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using static Pole.Features.WebServices.Application.Common.WebServiceHttpMappings;

namespace Pole.Features.WebServices.Application.Endpoints.Changes;

/// <summary>
///     Reads one change by its ID. <see cref="CurrentRelease" /> in place of the ID reads the change with the newest
///     release, which can be older than the newest change.
/// </summary>
[RequiresTenantPermission(WebServicesPermissions.Read)]
public sealed record GetWebServiceChangeRequest
    : IMediatorRequest<GetWebServiceChangeOutcome>, ITenantResourceByIdOperation<WebService>
{
    public const string CurrentRelease = "current";

    [FromRoute] public string Id { get; init; } = "";
    [FromRoute] public string ChangeId { get; init; } = "";
    [FromTenantHeader] public string TenantId { get; init; } = "";
}

public sealed record WebServiceChangeNotFound(
    string WebServiceId,
    string ChangeId
);

public union GetWebServiceChangeOutcome(
    WebServiceChangeDetailsDto,
    WebServiceNotFound,
    WebServiceChangeNotFound);

public sealed class GetWebServiceChangeValidator : AbstractValidator<GetWebServiceChangeRequest>
{
    public GetWebServiceChangeValidator()
    {
        RuleFor(request => request.Id).NotEmpty();
        RuleFor(request => request.ChangeId).NotEmpty();
    }
}

public sealed class GetWebServiceChangeHandler(
    LoadWebServiceById loadWebService,
    ReadWebServiceReleases readReleases,
    FindWebServiceChangeRelease findRelease,
    FindWebServiceSourceBuilds findBuilds,
    IGitOpsMutations git
) : IMediatorOutcomeHandler<GetWebServiceChangeRequest, GetWebServiceChangeOutcome>
{
    public async Task<GetWebServiceChangeOutcome> HandleAsync(
        GetWebServiceChangeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await loadWebService(request.TenantId, request.Id, cancellationToken) is not { } service)
            return new WebServiceNotFound(request.Id);

        var newest = (await readReleases(service.TenantId, service.Id, null, 1, cancellationToken)).FirstOrDefault();
        var release = request.ChangeId == GetWebServiceChangeRequest.CurrentRelease
            ? newest
            : await findRelease(service.TenantId, service.Id, request.ChangeId, cancellationToken);
        var buildId = release is null ? request.ChangeId : WebServiceChanges.BuildId(release);
        var buildsRead = await findBuilds(
            new WebServiceSourceBuildsRequest(service.TenantId, service.ResourceGroupId, service.Id),
            ObjectId.TryParse(buildId, out var id) ? [id.ToString()] : [],
            cancellationToken);
        var build = buildsRead is SourceBuildSummaries found ? found.Items.SingleOrDefault() : null;
        var managedByGit = await git.StatusAsync(
            new LoadGitResourceStatusRequest(service.TenantId, "WebService", service.Id),
            cancellationToken) is not null;
        var change = release is not null
            ?
            WebServiceChanges.ToChange(service, release, build, release.Id == newest?.Id, managedByGit)
            : build is not null
                ? WebServiceChanges.ToChange(build)
                : null;
        return change is null
            ? new WebServiceChangeNotFound(service.Id, request.ChangeId)
            : WebServiceChanges.ToDetails(change, release, buildsRead is SourceBuildSummaries);
    }
}

public static class GetWebServiceChangeEndpoint
{
    public static IEndpointRouteBuilder MapGetWebServiceChangeEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/{Id}/changes/{ChangeId}",
                async (
                    IMediator mediator, [AsParameters] GetWebServiceChangeRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        WebServiceChangeDetailsDto details => Results.Ok(details),
                        WebServiceNotFound error => MapError(error),
                        WebServiceChangeNotFound error => MapError(error),
                    });
                })
            .WithName("GetWebServiceChange")
            .WithSummary("Retrieves one change of a web service, or the one with the newest release as \"current\".")
            .Produces<WebServiceChangeDetailsDto>();
        return app;
    }
}
