// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Auditing;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Functions.Protocol;
using Pole.Mediator;

namespace Pole.Features.Functions.Application.Endpoints;

public static class RedeployFunctionApp
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapRedeployFunctionAppEndpoint()
        {
            app.MapPost(
                    "/{Name}/redeploy",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] RedeployFunctionAppRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            RedeployFunctionAppResponse redeployed => Results.Accepted(value: redeployed),
                            FunctionCommandError error => FunctionAppHttpMappings.MapCommandError(error),
                        }))
                .WithName("RedeployFunctionApp")
                .WithDescription(
                    "Runs the newest configuration of a Function App again as a new revision, for example after a " +
                    "Secret was rotated. This also works for an app that a Git repository manages. With If-Match, only the version that a read returned as its ETag is " +
                    "redeployed; otherwise the answer is 412.")
                .WithAuditActions(FunctionAudit.Redeployed)
                .Produces<RedeployFunctionAppResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

[RequiresTenantPermission(FunctionsPermissions.Write)]
public sealed record RedeployFunctionAppRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
) : IMediatorRequest<RedeployFunctionAppOutcome>, ITenantResourceByNameOperation<FunctionApp>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public sealed record RedeployFunctionAppResponse(
    string FunctionAppId,
    string RevisionId,
    int RevisionNumber,
    PlacementSummaryDto Placement
);

public union RedeployFunctionAppOutcome(RedeployFunctionAppResponse, FunctionCommandError);

internal sealed class RedeployFunctionAppHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    ChangeableFunctionApps apps,
    ReloadFunctionApp reloadApp,
    FunctionProvisioning provisioning,
    FunctionCommandTransaction transaction
) : IMediatorOutcomeHandler<RedeployFunctionAppRequest, RedeployFunctionAppOutcome>
{
    public async Task<RedeployFunctionAppOutcome> HandleAsync(
        RedeployFunctionAppRequest request,
        CancellationToken cancellationToken) => await ResourceDeploymentRevisionRetry.RunAsync(
            ct => AttemptAsync(request, ct),
            ChangeableFunctionApps.MustReadAgain,
            cancellationToken) switch
        {
            FunctionAppSaved saved => new RedeployFunctionAppResponse(
                saved.FunctionAppId,
                saved.RevisionId!,
                saved.RevisionNumber,
                saved.Placement!),
            FunctionCommandError error => error,
        };

    private async Task<FunctionCommandOutcome> AttemptAsync(
        RedeployFunctionAppRequest request,
        CancellationToken cancellationToken)
    {
        if (authorizedNames.IdOf(request, actors.Current) is not { } functionAppId)
            return new FunctionCommandError(new FunctionAppNameNotFound(request.Name));
        var expected = ResourceETag.ParseIfMatch(request.IfMatch);
        var loaded = await apps.LoadAsync(
            new FunctionAppToChange(request.TenantId, request.Name, functionAppId, expected, RefusesGitOwned: false),
            cancellationToken);
        if (loaded is FunctionCommandError refused)
            return refused;
        var target = (ChangeableFunctionApp)loaded.Value;
        var app = target.App;
        if (target.Revisions.LatestConfiguration is not { } newest)
            return new FunctionCommandError(new FunctionAppConfigurationUnavailable(app.Id));

        // The gateway speaks only its own protocol version, so a new revision always gets that one.
        var spec = newest.Spec with { RuntimeProtocolVersion = PoleFunctionProtocol.Version };
        var quota = FunctionQuotaAllocation.Peak(app.AdmittedQuota, FunctionQuotaAllocation.FromRevision(spec));
        return await transaction.RunAsync(
            new FunctionUsageChange(
                app.TenantId,
                app.Id,
                new UpdateQuotaMutation<FunctionQuotaAllocation>(app.AdmittedQuota, quota)),
            async (session, token) =>
            {
                if (await reloadApp(app, session, token) is not { } current)
                    return expected is null
                        ? new FunctionCommandError(new FunctionAppRevisionChanged(app.Id))
                        : new FunctionCommandError(new FunctionAppVersionChanged(app.Id));

                var configured = await provisioning.ConfigureAsync(
                    new FunctionConfigurationChange(
                        current,
                        spec,
                        current.Tags,
                        quota,
                        target.PreviousSecrets,
                        target.PlacementVersion,
                        target.Placement.Compute,
                        RepeatsConfiguration: true),
                    session,
                    token);
                return configured is PlacedFunctionApp placed
                    ? placed with { AuditEntry = FunctionAudit.Entry(current, FunctionAudit.Redeployed) }
                    : configured;
            },
            cancellationToken);
    }
}
