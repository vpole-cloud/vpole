// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Application.Admission;
using Pole.Features.DeploymentTargets.Application.Catalog;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.DeploymentTargets.Application.Endpoints;

/// <summary>What a tenant may know about the cluster. Its identity and settings stay under /platform.</summary>
[RequiresTenantPermission(DeploymentTargetsPermissions.Read)]
public sealed record GetClusterRequest(
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetClusterOutcome>, ITenantOperation;

/// <param name="AcceptsWorkloads">
///     False for every cause of a pause. The response does not say which one applies.
/// </param>
/// <param name="PublicAccess">Whether an application can be public. It does not depend on a pause.</param>
/// <param name="PublicBaseDomain">The domain of generated hostnames, also during a pause.</param>
/// <param name="NetworkPolicy">
///     Whether workloads are isolated. Null during a pause, because the value would reveal the cause.
/// </param>
public sealed record ClusterDto(
    bool AcceptsWorkloads,
    bool PublicAccess,
    string? PublicBaseDomain,
    NetworkPolicyReadiness? NetworkPolicy
);

public union GetClusterOutcome(ClusterDto);

public sealed class GetClusterHandler(
    LoadDeploymentTargets loadDeploymentTargets
) : IMediatorOutcomeHandler<GetClusterRequest, GetClusterOutcome>
{
    public async Task<GetClusterOutcome> HandleAsync(
        GetClusterRequest request,
        CancellationToken cancellationToken = default) =>
        (await loadDeploymentTargets(cancellationToken)).SingleOrDefault() is { } target
            ? ToDto(target)
            : new ClusterDto(
                AcceptsWorkloads: false,
                PublicAccess: false,
                PublicBaseDomain: null,
                NetworkPolicy: null);

    private static ClusterDto ToDto(DeploymentTarget target)
    {
        var accepts = DeploymentTargetAdmissionSupport.AdmitForWorkload(target) is DeploymentTargetLookupDto;
        return new ClusterDto(
            accepts,
            DeploymentTargetAdmissionSupport.HasRequiredCapabilities(
                target.ToLookupDto(),
                DeploymentTargetRequiredCapabilities.PublicIngress),
            target.WorkloadConfiguration.Ingress?.PublicBaseDomain,
            accepts ? target.ToNetworkPolicyDto().Readiness : null);
    }
}

public sealed class GetClusterRequestValidator : AbstractValidator<GetClusterRequest>
{
    public GetClusterRequestValidator() =>
        RuleFor(request => request.TenantId).MongoObjectId(TenantHeaders.TenantId);
}

public static class GetClusterEndpoint
{
    public static IEndpointRouteBuilder MapGetClusterEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/",
                async (
                    IMediator mediator, [AsParameters] GetClusterRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        ClusterDto cluster => Results.Ok(cluster),
                    });
                })
            .WithName("GetCluster")
            .Produces<ClusterDto>();
        return app;
    }
}
