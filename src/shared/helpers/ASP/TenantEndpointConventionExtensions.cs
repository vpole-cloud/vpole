// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;

namespace Pole.ASP.Helpers;

public static class TenantEndpointConventionExtensions
{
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
    ///     operation lacks its permission or required context, or a permission is missing from the catalog.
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
            foreach (var operation in method.GetParameters()
                         .Select(parameter => parameter.ParameterType)
                         .Where(IsMediatorRequest))
            {
                var error = OperationAccess.Validate(operation, catalog);
                if (error is not null && !(AllowUnclassifiedDuringMigration && OperationAccess.Of(operation).Count == 0))
                    throw new InvalidOperationException($"Endpoint '{endpoint.DisplayName}': {error}");
            }

            var requiresTenant = method.GetParameters()
                .Any(parameter => typeof(ITenantOperation).IsAssignableFrom(parameter.ParameterType));
            if (!requiresTenant)
                return;

            var metadata = endpoint.Metadata.OfType<TenantEndpointMetadata>().LastOrDefault();
            if (metadata?.ActiveTenant != ActiveTenantRequirement.Required)
                throw new InvalidOperationException(
                    $"Tenant endpoint '{endpoint.DisplayName}' must declare required active tenant context.");
        });
        return builder;
    }

    // TODO(#133): remove when every operation is classified.
    private const bool AllowUnclassifiedDuringMigration = true;

    private static bool IsMediatorRequest(Type type) => type.GetInterfaces()
        .Any(candidate => candidate.IsGenericType &&
            candidate.GetGenericTypeDefinition() == typeof(IMediatorRequest<>));
}
