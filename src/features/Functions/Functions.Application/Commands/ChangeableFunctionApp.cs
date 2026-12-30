// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Declarations;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Secrets.Contracts;

namespace Pole.Features.Functions.Application.Commands;

/// <param name="FunctionAppId">The app that the caller was authorized for. The name may belong to another one by now.</param>
/// <param name="RefusesGitOwned">The change is not for an app from Git, so waiting for its revision would not help.</param>
internal sealed record FunctionAppToChange(
    string TenantId,
    string Name,
    string FunctionAppId,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions,
    bool RefusesGitOwned
);

/// <summary>An app that can get a new revision now, with everything that the new revision builds on.</summary>
internal sealed record ChangeableFunctionApp(
    FunctionApp App,
    ResourceDeploymentPlanningItem Placement,
    FunctionAppRevisionReferences Revisions
)
{
    public FunctionPlacementVersion PlacementVersion =>
        new(Placement.DeploymentId, Placement.Revision, Placement.IsolationScopeId, Placement.Compute.ComputeProfileId);

    /// <summary>Secrets that the running and the newest revision use.</summary>
    public IReadOnlyList<ConsumerSecretKeyReference> PreviousSecrets =>
        new[] { Revisions.LatestConfiguration, Revisions.ActiveRevision }.OfType<FunctionRevision>()
            .SelectMany(revision => FunctionSecretReferences.From(revision.Spec.Configuration))
            .Distinct()
            .ToArray();
}

internal union ChangeableFunctionAppOutcome(ChangeableFunctionApp, FunctionCommandError);

/// <summary>What every new revision of an existing app is checked for before its transaction.</summary>
internal sealed class ChangeableFunctionApps(
    LoadFunctionAppByName loadApp,
    LoadFunctionAppRevisionReferences loadRevisions,
    LoadSinglePlacement loadPlacement,
    IGitOpsMutations git
)
{
    public async Task<ChangeableFunctionAppOutcome> LoadAsync(
        FunctionAppToChange request,
        CancellationToken cancellationToken)
    {
        var app = await loadApp(request.TenantId, request.Name, cancellationToken);
        if (app is null || app.Id != request.FunctionAppId)
            return new FunctionCommandError(new FunctionAppNameNotFound(request.Name));
        if (request.ExpectedVersions?.Contains(new ResourceVersion(app.Id, app.Revision)) == false)
            return new FunctionCommandError(new FunctionAppVersionChanged(app.Id));
        if (app.DesiredState == FunctionAppDesiredState.Deleting)
            return new FunctionCommandError(new FunctionAppIsDeleting(app.Id));
        if (app.PendingRevisionId is not null)
            return request.RefusesGitOwned && await git.StatusAsync(
                new LoadGitResourceStatusRequest(app.TenantId, FunctionDeclarations.Kind, app.Id),
                cancellationToken) is not null
                ? new FunctionCommandError(new FunctionAppGitOwnedConfiguration(app.Id))
                : new FunctionCommandError(new FunctionAppHasPendingRevision(app.Id));

        if (await loadPlacement(
                new ResourceDeploymentPlanningRequest(app.TenantId, FunctionResourceDeployment.ResourceType, app.Id),
                cancellationToken) is not { } placement ||
            placement.DeploymentId != app.Placement.ResourceDeploymentId ||
            placement.DeploymentTargetId != app.Placement.DeploymentTargetId)
            return new FunctionCommandError(new FunctionAppResourceDeploymentMissing(app.Id));

        var revisions = await loadRevisions(app, cancellationToken);
        return (app.ActiveRevisionId is not null && revisions.ActiveRevision is null) ||
            (app.Revision > 0 && revisions.LatestConfiguration is null)
                ? new FunctionCommandError(new FunctionAppConfigurationUnavailable(app.Id))
                : new ChangeableFunctionApp(app, placement, revisions);
    }

    /// <summary>The placement changed after the read, for example because its reconciliation went on.</summary>
    public static bool MustReadAgain(FunctionCommandOutcome outcome) => outcome.Value is FunctionCommandError
    {
        Value: ResourceDeploymentMutationError { Value: ResourceDeploymentChanged },
    };
}
