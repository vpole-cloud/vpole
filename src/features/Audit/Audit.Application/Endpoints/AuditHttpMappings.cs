// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.AspNetCore.Http;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Application.Reads;

namespace Pole.Features.Audit.Application.Endpoints;

/// <summary>Uses the same problem codes as tenant authorization, so the console handles both alike.</summary>
internal static class AuditHttpMappings
{
    public static IResult Map(AuditReadDenied denied, string tenantId) => (denied.MinimumRole is { } role
        ? new HttpProblem(
            (int)HttpStatusCode.Forbidden,
            PoleProblemTypeId.FromCode("tenant.authorization.role-required"),
            "Tenant role required",
            "tenant.authorization.role-required",
            $"The '{role}' tenant role or higher is required.",
            new Dictionary<string, object> { ["minimumRole"] = role.ToString().ToLowerInvariant() })
        : new HttpProblem(
            (int)HttpStatusCode.Forbidden,
            PoleProblemTypeId.FromCode("tenant.authorization.membership-required"),
            "Tenant membership required",
            "tenant.authorization.membership-required",
            "Tenant membership is required.",
            new Dictionary<string, object> { ["tenantId"] = tenantId })).ToHttpResult();
}
