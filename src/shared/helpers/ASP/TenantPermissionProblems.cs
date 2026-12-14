// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Pole.Features.Core.Multitenancy;

namespace Pole.ASP.Helpers;

/// <summary>The one 403 problem for a missing tenant or resource-group permission.</summary>
public static class TenantPermissionProblems
{
    public const string PermissionRequiredCode = "tenant.authorization.permission-required";

    public static HttpProblem PermissionRequired(string permission) => new(
        (int)HttpStatusCode.Forbidden,
        PoleProblemTypeId.FromCode(PermissionRequiredCode),
        "Tenant permission required",
        PermissionRequiredCode,
        "Your role in the active tenant does not allow this action.",
        new Dictionary<string, object>
        {
            ["permission"] = permission,
        });

    public static HttpProblem MapError(ResourceGroupPermissionRequired error) => PermissionRequired(error.Permission);
}
