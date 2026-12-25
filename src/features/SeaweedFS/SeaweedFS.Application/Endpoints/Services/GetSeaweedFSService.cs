// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.SeaweedFS.Application.Endpoints.Services;

using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Domain;

public union GetSeaweedFSServiceOutcome(SeaweedFSServiceDto, SeaweedFSNotFound);

[RequiresTenantPermission(SeaweedFSPermissions.Read)]
public sealed record GetSeaweedFSServiceRequest(
    [FromRoute] string Id,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetSeaweedFSServiceOutcome>, ITenantResourceByIdOperation<SeaweedFSService>;

public sealed class GetSeaweedFSServiceValidator : AbstractValidator<GetSeaweedFSServiceRequest>
{
    public GetSeaweedFSServiceValidator() => RuleFor(x => x.Id).MongoObjectId("SeaweedFS ID");
}

public sealed class GetSeaweedFSServiceHandler(
    LoadSeaweedFSById load,
    LoadResourceDeployment placement,
    IGitOpsMutations git
) : IMediatorOutcomeHandler<GetSeaweedFSServiceRequest, GetSeaweedFSServiceOutcome>
{
    public async Task<GetSeaweedFSServiceOutcome> HandleAsync(
        GetSeaweedFSServiceRequest request,
        CancellationToken cancellationToken = default)
    {
        var service = await load(request.TenantId, request.Id, cancellationToken);
        if (service is null || service.Lifecycle is DeletedSeaweedFSLifecycle)
            return new SeaweedFSNotFound();
        var deployment = await placement(
            new(request.TenantId, SeaweedFSResourceDeployment.ResourceType, request.Id),
            cancellationToken);
        var status = await git.StatusAsync(
            new LoadGitResourceStatusRequest(request.TenantId, SeaweedFSResourceDeployment.GitOpsKind, service.Id),
            cancellationToken);
        return service.ToDto(deployment) with { GitOps = status };
    }
}

public static class GetSeaweedFSServiceEndpoint
{
    public static IEndpointRouteBuilder MapGetSeaweedFSServiceEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/{Id}",
                async (
                    IMediator mediator, [AsParameters] GetSeaweedFSServiceRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    SeaweedFSServiceDto dto => Results.Ok(dto).WithETag(new ResourceVersion(dto.Id, dto.Revision)),
                    SeaweedFSNotFound => SeaweedFSHttpMappings.Problem(404, "not-found", "SeaweedFS resource not found")
                }))
            .WithName("GetSeaweedFSService")
            .WithDescription("Gets a SeaweedFS instance by its ID. The ETag is its version, for If-Match in a change.")
            .Produces<SeaweedFSServiceDto>();
        return app;
    }
}
