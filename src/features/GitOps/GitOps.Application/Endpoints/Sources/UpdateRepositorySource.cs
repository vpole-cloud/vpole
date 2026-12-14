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
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Domain;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.GitOps.Application.Endpoints.Sources;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateRepositorySourceBody(
    long ExpectedRevision,
    int PollIntervalSeconds,
    GitPrunePolicy Prune = GitPrunePolicy.Retain
);

[RequiresTenantPermission(GitOpsPermissions.Manage)]
public sealed record UpdateRepositorySourceRequest(
    [FromBody] UpdateRepositorySourceBody Body,
    [FromRoute] string Id,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<UpdateRepositorySourceOutcome>, ITenantOperation;

public union UpdateRepositorySourceOutcome(
    RepositorySourceView,
    GitSourceNotFound,
    GitSourceRevisionConflict,
    GitSourceInactive);

public sealed class UpdateRepositorySourceValidator : AbstractValidator<UpdateRepositorySourceRequest>
{
    public UpdateRepositorySourceValidator()
    {
        RuleFor(item => item.Id).MongoObjectId("Source ID");
        RuleFor(item => item.Body).NotNull();
        When(
            item => item.Body is not null,
            () =>
            {
                RuleFor(item => item.Body.ExpectedRevision).GreaterThan(0);
                RuleFor(item => item.Body.PollIntervalSeconds).InclusiveBetween(60, 86400);
                RuleFor(item => item.Body.Prune).IsInEnum();
            });
    }
}

public sealed class UpdateRepositorySourceHandler(
    GitRepositorySources sources,
    GitRepositoryQueries queries
) : IMediatorOutcomeHandler<UpdateRepositorySourceRequest, UpdateRepositorySourceOutcome>
{
    public async Task<UpdateRepositorySourceOutcome> HandleAsync(
        UpdateRepositorySourceRequest request,
        CancellationToken cancellationToken = default)
    {
        var tenantId = ObjectId.Parse(request.TenantId).ToString();
        var sourceId = ObjectId.Parse(request.Id).ToString();

        var outcome = await sources.ChangePolicyAsync(
            new ChangeGitSourcePolicy(
                tenantId,
                sourceId,
                request.Body.ExpectedRevision,
                new GitSyncPolicy(TimeSpan.FromSeconds(request.Body.PollIntervalSeconds)),
                request.Body.Prune),
            GitOpsSourceAudit.User(request.User),
            cancellationToken);
        return outcome switch
        {
            RepositorySource source => await queries.SourceAsync(source.TenantId, source.Id, cancellationToken) is
                { } current
                ? current
                : new GitSourceNotFound(),
            GitSourceNotFound missing => missing,
            GitSourceRevisionConflict stale => stale,
            GitSourceInactive inactive => inactive,
        };
    }
}

public static class UpdateRepositorySourceEndpoint
{
    public static IEndpointRouteBuilder MapUpdateRepositorySourceEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/{Id}",
                async (
                    IMediator mediator, [AsParameters] UpdateRepositorySourceRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    RepositorySourceView value => Results.Ok(value),
                    GitSourceNotFound value => RepositoryHttpMappings.Map(value),
                    GitSourceRevisionConflict value => RepositoryHttpMappings.Map(value),
                    GitSourceInactive inactive => RepositoryHttpMappings.Map(inactive),
                }))
            .WithName("UpdateGitRepositorySource")
            .WithAuditActions(GitOpsSourceAudit.Updated)
            .Produces<RepositorySourceView>()
            .WithMetadata(new RequestSizeLimitAttribute(SnapshotHttpLimits.MaximumSourceRequestBytes));
        return app;
    }
}
