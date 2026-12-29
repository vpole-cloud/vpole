// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Declarations;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Mediator;

namespace Pole.Features.Functions.Application.Commands;

public sealed record AcceptedFunctionRemoval(
    string FunctionAppId,
    IReadOnlyList<ResourceConnectionPlanningVersion> Connections
);

/// <summary>The app that the authorization of a user's command found by name.</summary>
internal sealed record AuthorizedFunctionRemoval(
    string FunctionAppId
);

/// <summary>
///     Git removes with the connections of its accepted plan. A user confirms them, also when the command claims a plan.
/// </summary>
internal union FunctionRemovalBasis(AcceptedFunctionRemoval, AuthorizedFunctionRemoval);

/// <summary>
///     Accepts the deletion of an app. The caller confirms the connections that they saw, because the deletion removes
///     them too.
/// </summary>
[RequiresTenantPermission(FunctionsPermissions.Delete)]
public sealed record DeleteFunctionApp(
    string TenantId,
    string Name,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    string? ConfirmedConnections = null,
    AcceptedFunctionRemoval? Accepted = null
) : IMediatorRequest<FunctionCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<FunctionApp>
{
    string ITenantResourceCommand.ResourceKind => FunctionDeclarations.Kind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Remove;
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public sealed class DeleteFunctionAppValidator : AbstractValidator<DeleteFunctionApp>
{
    public DeleteFunctionAppValidator() => RuleFor(command => command.ConfirmedConnections).MaximumLength(100);
}

internal sealed class DeleteFunctionAppHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadFunctionAppByName loadApp,
    ReloadFunctionApp reloadApp,
    LoadResourceDeployment loadSummary,
    LoadSinglePlacement loadPlacement,
    LoadResourceDeletionConfirmation loadConfirmation,
    ApplyFunctionAppDeletion delete,
    FunctionCommandTransaction transaction
) : IMediatorOutcomeHandler<DeleteFunctionApp, FunctionCommandOutcome>
{
    /// <summary>
    ///     A revision that becomes active or fails at this moment changes the admitted quota, so a user's deletion reads
    ///     the app again. A Git removal runs in the transaction of its run, which repeats as a whole.
    /// </summary>
    public Task<FunctionCommandOutcome> HandleAsync(DeleteFunctionApp command, CancellationToken cancellationToken)
    {
        if (authorizedNames.IdOf(command, actors.Current) is not { } authorizedId)
            return AttemptAsync(
                command,
                command.Accepted ?? throw new InvalidOperationException(
                    "An automation actor deletes only an app that it accepted."),
                cancellationToken);

        return ResourceDeploymentRevisionRetry.RunAsync(
            ct => AttemptAsync(command, new AuthorizedFunctionRemoval(authorizedId), ct),
            outcome => outcome.Value is FunctionCommandError
            {
                Value: FunctionAppDeletionChanged or ResourceDeploymentMutationError
                {
                    Value: ResourceDeploymentChanged,
                },
            },
            cancellationToken);
    }

    private async Task<FunctionCommandOutcome> AttemptAsync(
        DeleteFunctionApp command,
        FunctionRemovalBasis basis,
        CancellationToken cancellationToken)
    {
        var (expectedId, reviewedConnections) = basis switch
        {
            AcceptedFunctionRemoval accepted => (accepted.FunctionAppId, accepted.Connections),
            AuthorizedFunctionRemoval authorized => (authorized.FunctionAppId,
                (IReadOnlyList<ResourceConnectionPlanningVersion>?)null),
        };
        var app = await loadApp(command.TenantId, command.Name, cancellationToken);
        if (app is null || app.Id != expectedId)
            return new FunctionCommandError(new FunctionAppNameNotFound(command.Name));
        if (command.ExpectedVersions?.Contains(new ResourceVersion(app.Id, app.Revision)) == false)
            return new FunctionCommandError(new FunctionAppVersionChanged(app.Id));
        if (app.DesiredState == FunctionAppDesiredState.Deleting)
            return await transaction.RunUnchangedAsync(
                new PlacedFunctionApp(
                    app,
                    null,
                    await loadSummary(
                        new LoadResourceDeploymentRequest(
                            app.TenantId,
                            FunctionResourceDeployment.ResourceType,
                            app.Id),
                        cancellationToken: cancellationToken)),
                cancellationToken);

        if (await loadPlacement(
                new ResourceDeploymentPlanningRequest(app.TenantId, FunctionResourceDeployment.ResourceType, app.Id),
                cancellationToken) is not { } placement ||
            placement.DeploymentId != app.Placement.ResourceDeploymentId ||
            placement.DeploymentTargetId != app.Placement.DeploymentTargetId)
            return new FunctionCommandError(new FunctionAppResourceDeploymentMissing(app.Id));

        return await transaction.RunAsync(
            new FunctionUsageChange(
                app.TenantId,
                app.Id,
                new DeleteQuotaMutation<FunctionQuotaAllocation>(app.AdmittedQuota)),
            async (session, token) =>
            {
                if (await reloadApp(app, session, token) is not { } current)
                    return new FunctionCommandError(new FunctionAppDeletionChanged(app.Id));

                if (reviewedConnections is null && command.ConfirmedConnections != await loadConfirmation(
                        new ResourceDeletionConnectionsRequest(
                            current.TenantId,
                            FunctionResourceDeployment.ResourceType,
                            current.Id),
                        session,
                        token))
                    return new FunctionCommandError(new FunctionAppConnectionsNotConfirmed(current.Id));

                return await delete(
                        new ApplyFunctionAppDeletionRequest(
                            current,
                            new ResourceDeploymentExactMutationRequest(
                                current.TenantId,
                                FunctionResourceDeployment.ResourceType,
                                current.Id,
                                placement.DeploymentId,
                                placement.Revision,
                                new ComputeProfileReference(placement.Compute.ComputeProfileId),
                                ResourceRevision: current.NextRevisionNumber),
                            reviewedConnections),
                        session,
                        token) switch
                    {
                        FunctionAppDeletionApplied applied => new PlacedFunctionApp(
                            current,
                            null,
                            applied.Placement,
                            FunctionAudit.Entry(current, FunctionAudit.DeletionRequested)),
                        FunctionSecretBindingRemovalRequired bindings => new FunctionCommandError(bindings),
                        FunctionAppDeletionChanged changed => new FunctionCommandError(changed),
                        FunctionAppGitOwnedConfiguration owned => new FunctionCommandError(owned),
                        ResourceDeploymentMutationError rejected => new FunctionCommandError(rejected),
                    };
            },
            cancellationToken);
    }
}
