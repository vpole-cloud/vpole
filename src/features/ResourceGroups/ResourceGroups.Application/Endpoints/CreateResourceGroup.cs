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
using Pole.Features.ResourceGroups.Application.Common;
using Pole.Features.ResourceGroups.Application.ResourceGroups;
using Pole.Features.ResourceGroups.Domain;
using Pole.Mediator;

namespace Pole.Features.ResourceGroups.Application.Endpoints;

public static class CreateResourceGroup
{
    public static IEndpointRouteBuilder MapCreateResourceGroupEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/",
                async (
                    [AsParameters] CreateResourceGroupRequest request, [FromServices] IMediator mediator,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        ResourceGroupDto resourceGroup => Results.Created(
                            $"/resource-groups/{resourceGroup.Id}",
                            resourceGroup),
                        ResourceGroupNameAlreadyExists error => ResourceGroupHttpMappings.Map(error),
                    });
                })
            .WithName("CreateResourceGroup")
            .WithAuditActions(ResourceGroupAudit.Created)
            .WithSummary("Creates a new resource group.")
            .WithDescription("Creates a new resource group with the specified details.")
            .Produces<ResourceGroupDto>(StatusCodes.Status201Created);

        return app;
    }
}

[RequiresTenantPermission(ResourceGroupsPermissions.Write)]
public sealed record CreateResourceGroupRequest(
    [FromBody] CreateResourceGroupRequestBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<CreateResourceGroupOutcome>, ITenantAllResourceGroupsOperation;

public union CreateResourceGroupOutcome(ResourceGroupDto, ResourceGroupNameAlreadyExists);

public sealed record CreateResourceGroupRequestBody(
    string Name,
    string Description,
    ImmutableHashSet<string> Tags
);

public sealed class CreateResourceGroupHandler(
    PersistCreatedResourceGroup persistCreatedResourceGroup
) : IMediatorOutcomeHandler<CreateResourceGroupRequest, CreateResourceGroupOutcome>
{
    public async Task<CreateResourceGroupOutcome> HandleAsync(
        CreateResourceGroupRequest request,
        CancellationToken cancellationToken = default)
    {
        var createOptions = ResourceGroupFactory.DefaultCreateOptions with
        {
            Tags = request.Body.Tags,
        };
        var resourceGroup = ResourceGroupFactory.Create(
            tenantId: request.TenantId,
            name: request.Body.Name,
            description: request.Body.Description,
            options: createOptions);
        var defaultScope = IsolationScopeFactory.CreateDefault(
            request.TenantId,
            resourceGroup.Id,
            new IsolationScopeFactory.CreateOptions(resourceGroup.DefaultIsolationScopeId, resourceGroup.CreatedAtUtc));
        var persisted = await persistCreatedResourceGroup(
            resourceGroup,
            defaultScope,
            ResourceGroupAudit.User(request.User),
            cancellationToken);
        return persisted switch
        {
            ResourceGroup value => value.ToDto(resourceCount: 0),
            ResourceGroupNameAlreadyExists error => new CreateResourceGroupOutcome(error),
        };
    }
}

public sealed class CreateResourceGroupValidator : AbstractValidator<CreateResourceGroupRequest>
{
    public CreateResourceGroupValidator()
    {
        RuleFor(x => x.Body.Name).NotEmpty().MaximumLength(20);
        RuleFor(x => x.Body.Description).MaximumLength(200);
        RuleForEach(x => x.Body.Tags).NotEmpty().MaximumLength(30);
    }
}
