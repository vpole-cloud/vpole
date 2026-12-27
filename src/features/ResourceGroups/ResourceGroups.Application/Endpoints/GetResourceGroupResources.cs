// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ResourceGroups.Domain;
using System.ComponentModel;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Request;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Application.Common;
using Pole.Features.ResourceGroups.Application.ResourceGroups;
using Pole.Features.ResourceGroups.Application.ResourceRegistrations;
using Pole.Mediator;
using Pole.Validation;
using Pole.Workloads;

namespace Pole.Features.ResourceGroups.Application.Endpoints;

public static class GetResourceGroupResources
{
    public static IEndpointRouteBuilder MapGetResourceGroupResourcesEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/{ResourceGroupId}/resources",
                async (
                    IMediator mediator, [AsParameters] GetResourceGroupResourcesRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        PaginatedResponse<ResourceRegistrationDto> page => Results.Ok(page),
                        ResourceGroupNotFound error => ResourceGroupHttpMappings.Map(error),
                    });
                })
            .WithName("GetResourceGroupResources")
            .WithSummary("Retrieves resources registered in a resource group.")
            .Produces<PaginatedResponse<ResourceRegistrationDto>>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        return app;
    }
}

[RequiresTenantPermission(ResourceGroupsPermissions.Read)]
public sealed record GetResourceGroupResourcesRequest(
    [FromRoute] string ResourceGroupId,
    [FromTenantHeader] string TenantId,
    [FromQuery] [DefaultValue(1)] int PageNumber = 1,
    [FromQuery] [DefaultValue(20)] int PageSize = 20,
    [FromQuery] string? Search = null,
    [FromQuery] string? ResourceType = null
) : IMediatorRequest<GetResourceGroupResourcesOutcome>, ITenantResourceOperation<ResourceGroup>
{
    string ITenantResourceOperation<ResourceGroup>.ResourceId => ResourceGroupId;
}

public union GetResourceGroupResourcesOutcome(PaginatedResponse<ResourceRegistrationDto>, ResourceGroupNotFound);

public sealed class GetResourceGroupResourcesHandler(
    LoadResourceGroup loadResourceGroup,
    LoadResourceRegistrationPage loadResourceRegistrationPage,
    ResourceGroupLocators resourceTypes,
    LoadResourceDeploymentStates loadDeploymentStates,
    ITenantPermissionEvaluator permissions
) : IMediatorOutcomeHandler<GetResourceGroupResourcesRequest, GetResourceGroupResourcesOutcome>
{
    public async Task<GetResourceGroupResourcesOutcome> HandleAsync(
        GetResourceGroupResourcesRequest request,
        CancellationToken cancellationToken = default)
    {
        var group = await loadResourceGroup(request.TenantId, request.ResourceGroupId, cancellationToken);
        if (group is null)
            return new ResourceGroupNotFound(request.ResourceGroupId);

        var page = await loadResourceRegistrationPage(
            new ResourceRegistrationPageQuery(
                request.TenantId,
                request.ResourceGroupId,
                request.PageNumber,
                request.PageSize,
                request.Search,
                request.ResourceType is null ? null : ResourceTypeId.Create(request.ResourceType)),
            cancellationToken);
        var deployments = await LoadDeploymentsAsync(group, page.Items, cancellationToken);
        return new PaginatedResponse<ResourceRegistrationDto>(
            page.Items
                .Select(item => item.ToDto(
                    resourceTypes.FindNamed(item.ResourceTypeId)?.Named?.Kind,
                    deployments.GetValueOrDefault((item.ResourceTypeId, item.ResourceId))))
                .ToArray(),
            page.TotalCount,
            request.PageNumber,
            request.PageSize);
    }

    /// <summary>One query for each resource type on the page, and none without the permission for deployments.</summary>
    private async Task<IReadOnlyDictionary<(string Type, string Id), ResourceDeploymentStateDto>> LoadDeploymentsAsync(
        ResourceGroup group,
        IReadOnlyList<ResourceRegistration> resources,
        CancellationToken cancellationToken)
    {
        var states = new Dictionary<(string Type, string Id), ResourceDeploymentStateDto>();
        if (!permissions.Has(ResourceDeploymentReadPermission.Id, group.Id))
            return states;

        foreach (var type in resources.GroupBy(resource => resource.ResourceTypeId, StringComparer.Ordinal))
        {
            var loaded = await loadDeploymentStates(
                new LoadResourceDeploymentsRequest(
                    group.TenantId,
                    ResourceTypeId.Create(type.Key),
                    type.Select(resource => resource.ResourceId).ToArray()),
                cancellationToken);
            foreach (var (resourceId, state) in loaded)
                states[(type.Key, resourceId)] = state;
        }

        return states;
    }
}

public sealed class GetResourceGroupResourcesRequestValidator : AbstractValidator<GetResourceGroupResourcesRequest>
{
    public GetResourceGroupResourcesRequestValidator()
    {
        RuleFor(request => request.ResourceGroupId).MongoObjectId("Resource group ID");
        this.ValidatePage(request => request.PageNumber, request => request.PageSize);
        RuleFor(request => request.Search).MaximumLength(ResourceRegistrationFactory.MaximumDisplayNameLength);
        RuleFor(request => request.ResourceType).Must(type => type is null || ResourceTypeId.TryCreate(type, out _));
    }
}
