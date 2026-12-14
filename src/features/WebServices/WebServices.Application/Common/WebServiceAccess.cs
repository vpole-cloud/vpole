// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Common;

public union WebServiceAccessOutcome(WebService, WebServiceNotFound, ResourceGroupPermissionRequired);

/// <summary>
///     The user path of an action on an existing WebService: load it through the caller's read scope (an
///     invisible service is not found), then require the action's permission in the service's stored group.
/// </summary>
internal static class WebServiceAccess
{
    public static async Task<WebServiceAccessOutcome> AuthorizeAsync(
        this LoadVisibleWebServiceById loadVisibleWebService,
        ITenantPermissionEvaluator permissions,
        string webServiceId,
        string permission,
        CancellationToken cancellationToken)
    {
        var webService = await loadVisibleWebService(permissions.ReadScope, webServiceId, cancellationToken);
        if (webService is null)
            return new WebServiceNotFound(webServiceId);

        return permissions.Has(permission, webService.ResourceGroupId)
            ? webService
            : new ResourceGroupPermissionRequired(permission);
    }
}
