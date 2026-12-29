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
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Mediator;

namespace Pole.Features.Functions.Application.Commands;

/// <param name="SecretIds">The ID of every Secret that the command names.</param>
public sealed record AcceptedFunctionConfiguration(
    string FunctionAppId,
    string ComputeProfileId,
    ImmutableDictionary<string, string> SecretIds
);

/// <summary>
///     States what an app should run; it becomes a new revision. The name, route, group and scope never change, so the
///     command does not carry the last three. Without a compute profile the app keeps its own.
/// </summary>
[RequiresTenantPermission(FunctionsPermissions.Write)]
public sealed record ConfigureFunctionApp(
    string TenantId,
    string Name,
    FunctionAppSpec Spec,
    ImmutableHashSet<string> Tags,
    string? ComputeProfile = null,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    AcceptedFunctionConfiguration? Accepted = null
) : IMediatorRequest<FunctionCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<FunctionApp>,
    ITenantMultiResourceOperation
{
    string ITenantResourceCommand.ResourceKind => FunctionDeclarations.Kind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceByNameOperation.ResourceName => Name;

    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => SecretNames.Select(SecretTarget);

    internal IEnumerable<string> SecretNames =>
        Spec?.Configuration
            ?.SecretReferences
            ?.Values
            .Select(reference => reference?.Secret ?? "")
            .Distinct(StringComparer.Ordinal) ?? [];

    /// <summary>Reading a Secret is enough to name it. Its value still needs a binding for this app.</summary>
    internal static ResourceTarget SecretTarget(string name) => ResourceTarget.KnownByName(
        SecretResourceType.Id.Value,
        name,
        ResourceAccess.Read);
}

public sealed class ConfigureFunctionAppValidator : AbstractValidator<ConfigureFunctionApp>
{
    public ConfigureFunctionAppValidator()
    {
        RuleFor(command => command.Spec).NotNull().SetValidator(new FunctionAppSpecValidator());
        RuleFor(command => command.Tags).NotNull();
    }
}

internal sealed class ConfigureFunctionAppHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadFunctionAppByName loadApp,
    ReloadFunctionApp reloadApp,
    LoadFunctionAppRevisionReferences loadRevisions,
    LoadSinglePlacement loadPlacement,
    FunctionReferenceResolver references,
    FunctionProvisioning provisioning,
    IGitOpsMutations git,
    FunctionCommandTransaction transaction
) : IMediatorOutcomeHandler<ConfigureFunctionApp, FunctionCommandOutcome>
{
    public Task<FunctionCommandOutcome>
        HandleAsync(ConfigureFunctionApp command, CancellationToken cancellationToken) =>
        ResourceDeploymentRevisionRetry.RunAsync(
            ct => AttemptAsync(command, ct),
            outcome => outcome.Value is FunctionCommandError
            {
                Value: ResourceDeploymentMutationError { Value: ResourceDeploymentChanged },
            },
            cancellationToken);

    private async Task<FunctionCommandOutcome> AttemptAsync(
        ConfigureFunctionApp command,
        CancellationToken cancellationToken)
    {
        var accepted = Resolve(command, actors.Current);
        var app = await loadApp(command.TenantId, command.Name, cancellationToken);
        if (app is null || app.Id != accepted.FunctionAppId)
            return new FunctionCommandError(new FunctionAppNameNotFound(command.Name));
        if (command.ExpectedVersions?.Contains(new ResourceVersion(app.Id, app.Revision)) == false)
            return new FunctionCommandError(new FunctionAppVersionChanged(app.Id));
        if (app.DesiredState == FunctionAppDesiredState.Deleting)
            return new FunctionCommandError(new FunctionAppIsDeleting(app.Id));
        if (app.PendingRevisionId is not null)
            // Waiting for the revision does not help a user when the app belongs to its repository.
            return accepted.ByUser && await git.StatusAsync(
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

        var selection = await references.SelectComputeAsync(
            new FunctionComputeSelection(
                app.TenantId,
                command.ComputeProfile,
                accepted.ComputeProfileId,
                command.Spec.Resources,
                placement),
            cancellationToken);
        if (selection is FunctionCommandError unavailable)
            return unavailable;
        var compute = (ResourceDeploymentComputeConfiguration)selection.Value;

        var revisions = await loadRevisions(app, cancellationToken);
        if ((app.ActiveRevisionId is not null && revisions.ActiveRevision is null) ||
            (app.Revision > 0 && revisions.LatestConfiguration is null))
            return new FunctionCommandError(new FunctionAppConfigurationUnavailable(app.Id));
        var spec = command.Spec.ToRevisionSpec(
            accepted.SecretIds,
            revisions.ActiveRevision ?? revisions.LatestConfiguration,
            revisions.LatestConfiguration?.Spec.Image);
        var quota = FunctionQuotaAllocation.Peak(app.AdmittedQuota, FunctionQuotaAllocation.FromRevision(spec));

        return await transaction.RunAsync(
            new FunctionUsageChange(
                app.TenantId,
                app.Id,
                new UpdateQuotaMutation<FunctionQuotaAllocation>(app.AdmittedQuota, quota)),
            async (session, token) =>
            {
                if (await reloadApp(app, session, token) is not { } current)
                    return command.ExpectedVersions is null
                        ? new FunctionCommandError(new FunctionAppRevisionChanged(app.Id))
                        : new FunctionCommandError(new FunctionAppVersionChanged(app.Id));

                var configured = await provisioning.ConfigureAsync(
                    new FunctionConfigurationChange(
                        current,
                        spec,
                        command.Tags,
                        quota,
                        PreviousSecrets(revisions),
                        placement,
                        compute),
                    session,
                    token);
                if (configured is not PlacedFunctionApp placed)
                    return configured;

                var changes = FunctionAudit.DeclarationChanges(
                    revisions.LatestConfiguration?.Spec,
                    spec,
                    (placement.Compute.ComputeProfileId, placement.Compute.DisplayName),
                    (compute.ComputeProfileId, compute.DisplayName),
                    current.Tags,
                    command.Tags);
                return changes.Count == 0
                    ? placed
                    : placed with { AuditEntry = FunctionAudit.Entry(current, FunctionAudit.Updated, changes) };
            },
            cancellationToken);
    }

    /// <summary>
    ///     A user's IDs come only from the authorization of this command, Git's only from its accepted plan. Neither
    ///     looks a name up again.
    /// </summary>
    private ResolvedIds Resolve(ConfigureFunctionApp command, Actor actor)
    {
        if (authorizedNames.IdOf(command, actor) is { } appId)
            return new ResolvedIds(
                ByUser: true,
                appId,
                null,
                command.SecretNames.ToImmutableDictionary(
                    name => name,
                    name => authorizedNames.TargetIdOf(command, ConfigureFunctionApp.SecretTarget(name), actor)!,
                    StringComparer.Ordinal));

        var accepted = command.Accepted ?? throw new InvalidOperationException(
            "An automation actor configures only an app that it accepted.");
        return new ResolvedIds(ByUser: false, accepted.FunctionAppId, accepted.ComputeProfileId, accepted.SecretIds);
    }

    private static ConsumerSecretKeyReference[] PreviousSecrets(FunctionAppRevisionReferences revisions) =>
        new[] { revisions.LatestConfiguration, revisions.ActiveRevision }.OfType<FunctionRevision>()
            .SelectMany(revision => FunctionSecretReferences.From(revision.Spec.Configuration))
            .Distinct()
            .ToArray();

    private sealed record ResolvedIds(
        bool ByUser,
        string FunctionAppId,
        string? ComputeProfileId,
        ImmutableDictionary<string, string> SecretIds
    );
}
