// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Request;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Domain;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.Telemetry.Application.Endpoints;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(TelemetryGroupDefaultUserDto), "GroupDefault")]
[JsonDerivedType(typeof(TelemetryResourceUserDto), "Resource")]
public closed record TelemetryDestinationUserDto;

/// <summary>The default of a group. Its resources use the destination while they have no choice of their own.</summary>
public sealed record TelemetryGroupDefaultUserDto(
    string ResourceGroupId,
    TelemetrySignalsDto Signals
) : TelemetryDestinationUserDto;

/// <param name="Name">Null when the resource is not registered any more.</param>
/// <param name="Signals">The chosen signals that a resource of this type can send.</param>
public sealed record TelemetryResourceUserDto(
    string ResourceType,
    string ResourceId,
    string? Name,
    string ResourceGroupId,
    TelemetrySignalsDto Signals
) : TelemetryDestinationUserDto;

/// <param name="HiddenUsers">
///     Somebody uses the destination in a group whose bindings the caller may not read. How many and where is not shown.
/// </param>
public sealed record TelemetryDestinationUsersDto(
    PaginatedResponse<TelemetryDestinationUserDto> Visible,
    bool HiddenUsers
);

/// <summary>
///     Authorized in the destination's group. The answer names only users in groups where the caller may also read
///     bindings.
/// </summary>
[RequiresTenantPermission(TelemetryPermissions.DestinationsRead)]
public sealed record ListTelemetryDestinationUsersRequest(
    [FromTenantHeader] string TenantId,
    [FromRoute] string Id,
    [FromQuery] int PageNumber = 1,
    [FromQuery] int PageSize = 20
) : IMediatorRequest<ListTelemetryDestinationUsersOutcome>, ITenantResourceByIdOperation<TelemetryDestination>;

public union ListTelemetryDestinationUsersOutcome(TelemetryDestinationUsersDto);

public sealed class ListTelemetryDestinationUsersValidator : AbstractValidator<ListTelemetryDestinationUsersRequest>
{
    public ListTelemetryDestinationUsersValidator()
    {
        RuleFor(request => request.Id).MongoObjectId("Resource ID");
        this.ValidatePage(request => request.PageNumber, request => request.PageSize, 100);
    }
}

public sealed class ListTelemetryDestinationUsersHandler(
    TelemetryDestinationUsers users,
    LoadRegisteredResources loadResources,
    BindableTelemetryResources bindable,
    ITenantPermissionEvaluator permissions
) : IMediatorOutcomeHandler<ListTelemetryDestinationUsersRequest, ListTelemetryDestinationUsersOutcome>
{
    public async Task<ListTelemetryDestinationUsersOutcome> HandleAsync(
        ListTelemetryDestinationUsersRequest request,
        CancellationToken ct = default)
    {
        // One read gives the page, the total and the hidden users, so they agree.
        var scope = permissions.ReadScopeFor(TelemetryPermissions.BindingsRead);
        var id = ObjectId.Parse(request.Id).ToString();
        var byVisibility = (await users.LoadAsync(request.TenantId, [id], ct))[id]
            .ToLookup(user => scope.Includes(user.ResourceGroupId));
        var visible = byVisibility[true].ToArray();
        var page = visible.Skip((request.PageNumber - 1) * request.PageSize).Take(request.PageSize).ToArray();
        var resources = page.Select(user => user.Resource).OfType<RegisteredResourceIdentity>().ToArray();
        var names = resources.Length == 0
            ? []
            : (await loadResources(new LoadRegisteredResourcesRequest(request.TenantId, resources), ct)).ToDictionary(
                resource => new RegisteredResourceIdentity(resource.ResourceTypeId, resource.ResourceId),
                resource => resource.DisplayName);
        return new TelemetryDestinationUsersDto(
            new PaginatedResponse<TelemetryDestinationUserDto>(
                page.Select(ToDto).ToArray(),
                visible.Length,
                request.PageNumber,
                request.PageSize),
            byVisibility[false].Any());

        TelemetryDestinationUserDto ToDto(TelemetryDestinationUser user) => user.Resource is { } resource
            ? new TelemetryResourceUserDto(
                resource.ResourceTypeId.Value,
                resource.ResourceId,
                names.GetValueOrDefault(resource),
                user.ResourceGroupId,
                user.Signals.And(bindable.SignalsOf(resource.ResourceTypeId.Value)).ToDto())
            : new TelemetryGroupDefaultUserDto(user.ResourceGroupId, user.Signals.ToDto());
    }
}

public static class ListTelemetryDestinationUsersEndpoint
{
    public static IEndpointRouteBuilder MapListTelemetryDestinationUsers(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/destinations/{Id}/users",
                async (
                    IMediator mediator, [AsParameters] ListTelemetryDestinationUsersRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    TelemetryDestinationUsersDto value => Results.Ok(value),
                }))
            .WithName("Telemetry.ListDestinationUsers")
            .Produces<TelemetryDestinationUsersDto>();
        return endpoints;
    }
}
