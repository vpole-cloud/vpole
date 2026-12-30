// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using FluentValidation;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Declarations;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Mediator;
using static Pole.Features.Functions.Application.Declarations.FunctionDeclarations;

namespace Pole.Features.Functions.Application.Commands;

/// <param name="SecretIds">The ID of every Secret that the command names.</param>
public sealed record AcceptedFunctionConfiguration(
    string FunctionAppId,
    string ComputeProfileId,
    ImmutableDictionary<string, string> SecretIds
);

/// <summary>
///     States what an app should run; it becomes a new revision, unless the app runs exactly that already. The name,
///     route, group and scope never change, so the command does not carry the last three. Without a compute profile the
///     app keeps its own.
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

    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => NamedFunctionSecrets.TargetsOf(Spec);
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
    ChangeableFunctionApps apps,
    ReloadFunctionApp reloadApp,
    LoadResourceDeployment loadSummary,
    FunctionReferenceResolver references,
    FunctionProvisioning provisioning,
    FunctionCommandTransaction transaction
) : IMediatorOutcomeHandler<ConfigureFunctionApp, FunctionCommandOutcome>
{
    public Task<FunctionCommandOutcome>
        HandleAsync(ConfigureFunctionApp command, CancellationToken cancellationToken) =>
        ResourceDeploymentRevisionRetry.RunAsync(
            ct => AttemptAsync(command, ct),
            ChangeableFunctionApps.MustReadAgain,
            cancellationToken);

    private async Task<FunctionCommandOutcome> AttemptAsync(
        ConfigureFunctionApp command,
        CancellationToken cancellationToken)
    {
        var accepted = Resolve(command, actors.Current);
        var loaded = await apps.LoadAsync(
            new FunctionAppToChange(
                command.TenantId,
                command.Name,
                accepted.FunctionAppId,
                command.ExpectedVersions,
                accepted.ByUser),
            cancellationToken);
        if (loaded is FunctionCommandError refused)
            return refused;
        var target = (ChangeableFunctionApp)loaded.Value;
        var (app, placement, revisions) = target;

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

        var spec = command.Spec.ToRevisionSpec(
            accepted.SecretIds,
            revisions.ActiveRevision ?? revisions.LatestConfiguration,
            revisions.LatestConfiguration?.Spec.Image);
        if (revisions.LatestConfiguration is { } newest && newest.Id == app.ActiveRevisionId &&
            compute.ComputeProfileId == placement.Compute.ComputeProfileId && app.Tags.SetEquals(command.Tags) &&
            JsonElement.DeepEquals(ManagedSpec(newest.Spec), ManagedSpec(spec)))
        {
            var summary = await loadSummary(
                new LoadResourceDeploymentRequest(app.TenantId, FunctionResourceDeployment.ResourceType, app.Id),
                cancellationToken: cancellationToken);
            // Nothing repeats a placement that failed for good, so equal values are a new attempt then.
            if (summary is not { Status: ResourceDeploymentStatus.Failed, Retryable: false })
                return await transaction.RunUnchangedAsync(
                    app.TenantId,
                    (session, token) => provisioning.KeepAsync(app, newest, summary, session, token),
                    cancellationToken);
        }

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
                        target.PreviousSecrets,
                        target.PlacementVersion,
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
                NamedFunctionSecrets.IdsOf(command.Spec, command, authorizedNames, actor));

        var accepted = command.Accepted ?? throw new InvalidOperationException(
            "An automation actor configures only an app that it accepted.");
        return new ResolvedIds(ByUser: false, accepted.FunctionAppId, accepted.ComputeProfileId, accepted.SecretIds);
    }

    private sealed record ResolvedIds(
        bool ByUser,
        string FunctionAppId,
        string? ComputeProfileId,
        ImmutableDictionary<string, string> SecretIds
    );
}
