// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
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

[RequiresTenantPermission(WebServicesPermissions.Read)]
public sealed record GetWebServiceChangesRequest
    : IMediatorRequest<GetWebServiceChangesOutcome>, ITenantResourceByIdOperation<WebService>
{
    [FromRoute] public string Id { get; init; } = "";
    [FromQuery] public string? After { get; init; }
    [FromQuery] public int? PageSize { get; init; }
    [FromTenantHeader] public string TenantId { get; init; } = "";
}

public union GetWebServiceChangesOutcome(WebServiceChangePageDto, WebServiceNotFound);

public sealed class GetWebServiceChangesValidator : AbstractValidator<GetWebServiceChangesRequest>
{
    private const int MaximumPageSize = 50;

    public GetWebServiceChangesValidator()
    {
        RuleFor(request => request.Id).NotEmpty();
        RuleFor(request => request.PageSize).InclusiveBetween(1, MaximumPageSize);
        RuleFor(request => request.After)
            .Must(value => value is null || WebServiceChangeCursor.TryParse(value, out _))
            .WithMessage("The position is not one that this list returned.");
    }
}

public sealed class GetWebServiceChangesHandler(
    LoadWebServiceById loadWebService,
    ReadWebServiceReleases readReleases,
    FindReleasedSourceBuilds findReleasedBuilds,
    ReadWebServiceSourceBuilds readBuilds,
    FindWebServiceSourceBuilds findBuilds,
    IGitOpsMutations git
) : IMediatorOutcomeHandler<GetWebServiceChangesRequest, GetWebServiceChangesOutcome>
{
    private const int DefaultPageSize = 20;

    public async Task<GetWebServiceChangesOutcome> HandleAsync(
        GetWebServiceChangesRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await loadWebService(request.TenantId, request.Id, cancellationToken) is not { } service)
            return new WebServiceNotFound(request.Id);

        WebServiceChangeCursor? after = WebServiceChangeCursor.TryParse(request.After, out var parsed) ? parsed : null;
        var pageSize = request.PageSize ?? DefaultPageSize;
        // One more than the page has room for shows that older ones exist.
        var limit = pageSize + 1;
        var history = new WebServiceSourceBuildsRequest(service.TenantId, service.ResourceGroupId, service.Id);
        var buildsRead = await readBuilds(
            new WebServiceSourceBuildsPageRequest(history, after?.Build, limit),
            cancellationToken);
        var builds = buildsRead is SourceBuildSummaries read ? read.Items : [];
        var released = await findReleasedBuilds(
            service.TenantId,
            service.Id,
            builds.Select(build => build.Id).ToArray(),
            cancellationToken);
        // Releases come last and add their builds, so a build that gets its release meanwhile is one row, not none.
        var releases = await readReleases(
            service.TenantId,
            service.Id,
            after?.ReleaseRevision,
            limit,
            cancellationToken);
        released = released.Concat(releases.Select(WebServiceChanges.BuildId).OfType<string>())
            .ToHashSet(StringComparer.Ordinal);

        var page = WebServiceChanges.Merge(releases, builds, released, after, pageSize);
        var known = builds.ToDictionary(build => build.Id, StringComparer.Ordinal);
        var missing = page.Rows
            .Select(row => row.Release is { } release ? WebServiceChanges.BuildId(release) : null)
            .OfType<string>()
            .Where(id => !known.ContainsKey(id))
            .ToArray();
        if (buildsRead is SourceBuildSummaries && missing.Length > 0 &&
            await findBuilds(history, missing, cancellationToken) is SourceBuildSummaries found)
            foreach (var build in found.Items)
                known[build.Id] = build;

        // Only the first page can have the newest release, and it is the first one there.
        var current = after?.ReleaseRevision is null ? releases.FirstOrDefault()?.Id : null;
        var managedByGit = await git.StatusAsync(
            new LoadGitResourceStatusRequest(service.TenantId, "WebService", service.Id),
            cancellationToken) is not null;
        return new WebServiceChangePageDto(
            page.Rows
                .Select(row => row switch
                {
                    { Release: { } release } => WebServiceChanges.ToChange(
                        service,
                        release,
                        WebServiceChanges.BuildId(release) is { } buildId ? known.GetValueOrDefault(buildId) : null,
                        release.Id == current,
                        managedByGit),
                    { Build: { } build } => WebServiceChanges.ToChange(build),
                    _ => throw new InvalidOperationException("A change has a release or a build."),
                })
                .ToArray(),
            page.Next?.Encode(),
            buildsRead is SourceBuildSummaries);
    }
}

public static class GetWebServiceChangesEndpoint
{
    public static IEndpointRouteBuilder MapGetWebServiceChangesEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/{Id}/changes",
                async (
                    IMediator mediator, [AsParameters] GetWebServiceChangesRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        WebServiceChangePageDto page => Results.Ok(page),
                        WebServiceNotFound error => MapError(error),
                    });
                })
            .WithName("GetWebServiceChanges")
            .WithSummary("Retrieves the builds and releases of a web service as one list of changes, newest first.")
            .Produces<WebServiceChangePageDto>();
        return app;
    }
}
