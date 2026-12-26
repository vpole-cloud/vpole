// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;

namespace Pole.ASP.Helpers;

/// <summary>The Mediator request that an endpoint sends when it is not one of the endpoint's parameters.</summary>
public sealed record SentRequestMetadata(
    Type RequestType
);

public static class TenantEndpointConventionExtensions
{
    /// <summary>
    ///     Declares the command that an endpoint builds from its HTTP request. Startup checks the command's access
    ///     declarations as if the endpoint bound it directly.
    /// </summary>
    public static RouteHandlerBuilder Sends<TRequest>(this RouteHandlerBuilder builder)
        where TRequest : class => builder.WithMetadata(new SentRequestMetadata(typeof(TRequest)));

    /// <summary>Requires tenant context for a group and validates its endpoint overrides.</summary>
    public static TBuilder RequireTenantContext<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new TenantEndpointMetadata()).ValidateTenantContextDeclarations();

    /// <summary>Ignores the tenant header; authentication and operation authorization still apply.</summary>
    public static TBuilder WithoutTenantContext<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new TenantEndpointMetadata(ActiveTenantRequirement.None));

    /// <summary>
    ///     Fails endpoint construction when a Mediator request lacks exactly one access classification, a tenant
    ///     operation lacks its permission or required context, a permission is missing from the catalog, or a
    ///     resource-group target is missing, misplaced or has no registered locator.
    /// </summary>
    public static TBuilder ValidateTenantContextDeclarations<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.Finally(endpoint =>
        {
            var method = endpoint.Metadata.OfType<MethodInfo>().LastOrDefault();
            if (method is null)
                return;

            var catalog = endpoint.ApplicationServices.GetService<TenantPermissionCatalog>();
            var locators = endpoint.ApplicationServices.GetService<ResourceGroupLocators>();
            var parameters = method.GetParameters().Select(parameter => parameter.ParameterType).ToArray();
            var operations = parameters.Where(IsMediatorRequest)
                .Concat(endpoint.Metadata.OfType<SentRequestMetadata>().Select(metadata => metadata.RequestType))
                .ToArray();
            if (operations.Length == 0 && method.GetParameters().Any(BindsTenant))
                throw new InvalidOperationException(
                    $"Endpoint '{endpoint.DisplayName}' binds the active tenant but no Mediator request; " +
                    $"declare the command it sends with {nameof(Sends)}.");

            foreach (var operation in operations)
            {
                var error = OperationAccess.Validate(operation, catalog, locators);
                if (error is not null)
                    throw new InvalidOperationException($"Endpoint '{endpoint.DisplayName}': {error}");
            }

            if (!operations.Concat(parameters).Any(IsTenantOperation))
                return;

            var metadata = endpoint.Metadata.OfType<TenantEndpointMetadata>().LastOrDefault();
            if (metadata?.ActiveTenant != ActiveTenantRequirement.Required)
                throw new InvalidOperationException(
                    $"Tenant endpoint '{endpoint.DisplayName}' must declare required active tenant context.");
        });
        return builder;
    }

    private static bool IsTenantOperation(Type type) => typeof(ITenantOperation).IsAssignableFrom(type);

    /// <summary>The attribute may be on the parameter itself, or in its type on a constructor parameter or a property.</summary>
    private static bool BindsTenant(ParameterInfo parameter) => IsTenantHeader(parameter) ||
        parameter.ParameterType
            .GetConstructors()
            .SelectMany(constructor => constructor.GetParameters())
            .Any(IsTenantHeader) || parameter.ParameterType.GetProperties().Any(IsTenantHeader);

    private static bool IsTenantHeader(ICustomAttributeProvider member) =>
        member.IsDefined(typeof(FromTenantHeaderAttribute), inherit: false);

    private static bool IsMediatorRequest(Type type) => type.GetInterfaces()
        .Any(candidate => candidate.IsGenericType &&
            candidate.GetGenericTypeDefinition() == typeof(IMediatorRequest<>));
}
