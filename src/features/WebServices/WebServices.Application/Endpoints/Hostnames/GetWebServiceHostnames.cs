// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Domains.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Queries;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.WebServices.Application.Common.WebServiceHttpMappings;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Endpoints.Hostnames;

public static class GetWebServiceHostnames
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapGetWebServiceHostnamesEndpoint()
        {
            app.MapGet(
                    "/{Id}/hostnames",
                    async (
                            IMediator mediator, [AsParameters] GetWebServiceHostnamesRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            IReadOnlyList<WebServiceHostnameBindingDto> value => Results.Ok(value),
                            WebServiceNotFound error => MapError(error),
                        }))
                .WithName("GetWebServiceHostnames")
                .Produces<IReadOnlyList<WebServiceHostnameBindingDto>>();
            return app;
        }
    }
}

public sealed record WebServiceHostnameBindingDto(
    string Id,
    string TenantId,
    string TenantDomainZoneId,
    string DeploymentTargetId,
    string ResourceType,
    string ResourceId,
    string ResourceDeploymentId,
    string RelativeName,
    string Hostname,
    string Kind,
    DateTime CreatedAtUtc,
    string? TechnicalName,
    GitResourceStatus? GitOps
)
{
    public static WebServiceHostnameBindingDto
        FromSnapshot(HostnameBindingSnapshot binding, GitResourceStatus? status) => new(
        binding.Id,
        binding.TenantId,
        binding.TenantDomainZoneId,
        binding.DeploymentTargetId,
        binding.ResourceType,
        binding.ResourceId,
        binding.ResourceDeploymentId,
        binding.RelativeName,
        binding.Hostname,
        binding.Kind,
        binding.CreatedAtUtc,
        binding.TechnicalName,
        status);
}

public union GetWebServiceHostnamesOutcome(
    IReadOnlyList<WebServiceHostnameBindingDto>,
    WebServiceNotFound);

[RequiresTenantPermission(WebServicesPermissions.Read)]
public sealed record GetWebServiceHostnamesRequest(
    [FromRoute] string Id,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetWebServiceHostnamesOutcome>, ITenantResourceByIdOperation<WebService>;

public sealed class GetWebServiceHostnamesHandler(
    LoadWebServiceById loadWebService,
    LoadResourceDeploymentSet loadPlacements,
    LoadHostnameBindingsForDeployment loadHostnameBindingsForDeployment,
    IGitOpsMutations git
) : IMediatorOutcomeHandler<GetWebServiceHostnamesRequest, GetWebServiceHostnamesOutcome>
{
    public async Task<GetWebServiceHostnamesOutcome> HandleAsync(
        GetWebServiceHostnamesRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await loadWebService(request.TenantId, request.Id, cancellationToken) is null)
            return new WebServiceNotFound(request.Id);

        var placements = await loadPlacements(
            new LoadResourceDeploymentSetRequest(
                TenantId: request.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: request.Id),
            cancellationToken: cancellationToken);
        if (placements.SingleOrDefault() is not { } placement)
            return new GetWebServiceHostnamesOutcome([]);

        var snapshots = await loadHostnameBindingsForDeployment(
            new LoadHostnameBindingsForDeploymentRequest(
                TenantId: request.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: request.Id,
                ResourceDeploymentId: placement.DeploymentId),
            cancellationToken: cancellationToken);
        var statuses = await git.StatusesAsync(
            new LoadGitResourceStatusesRequest(
                request.TenantId,
                "HostnameBinding",
                snapshots.Select(item => item.Id).ToArray()),
            cancellationToken);
        return new GetWebServiceHostnamesOutcome(
            snapshots.Select(item =>
                    WebServiceHostnameBindingDto.FromSnapshot(item, statuses.GetValueOrDefault(item.Id)))
                .ToArray());
    }
}

public sealed class GetWebServiceHostnamesValidator
    : AbstractValidator<GetWebServiceHostnamesRequest>
{
    public GetWebServiceHostnamesValidator()
    {
        RuleFor(request => request.Id).MongoObjectId("Web service ID");
    }
}
