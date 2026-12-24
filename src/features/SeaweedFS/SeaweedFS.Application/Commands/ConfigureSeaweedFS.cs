// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Mediator;

namespace Pole.Features.SeaweedFS.Application.Commands;

/// <summary>The IDs that a plan accepted for the instance and its metadata cluster.</summary>
public sealed record AcceptedSeaweedFSConfiguration(
    string SeaweedFSId,
    string? MetadataPostgresId = null
);

/// <summary>
///     Changes the tags of an instance, and activates it when it was only prepared. Everything else is fixed at creation.
///     An activation claims the metadata database, so it must name the cluster in <see cref="MetadataPostgres" />.
/// </summary>
[RequiresTenantPermission(SeaweedFSPermissions.Write)]
public sealed record ConfigureSeaweedFS(
    string TenantId,
    string Name,
    ImmutableHashSet<string> Tags,
    string? MetadataPostgres = null,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    AcceptedSeaweedFSConfiguration? Accepted = null
) : IMediatorRequest<SeaweedFSCommandOutcome>, ITenantResourceCommand,
    ITenantResourceByNameOperation<SeaweedFSService>, ITenantMultiResourceOperation
{
    string ITenantResourceCommand.ResourceKind => SeaweedFSResourceDeployment.GitOpsKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceByNameOperation.ResourceName => Name;

    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets =>
        MetadataPostgresTarget.Of(MetadataPostgres);
}

public sealed class ConfigureSeaweedFSValidator : AbstractValidator<ConfigureSeaweedFS>
{
    public ConfigureSeaweedFSValidator() => RuleFor(command => command.Tags).SeaweedFSTags();
}

internal sealed class ConfigureSeaweedFSHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadSeaweedFSByName loadInstance,
    ReloadSeaweedFS reloadInstance,
    LoadSinglePlacement loadSinglePlacement,
    SeaweedFSProvisioning provisioning,
    SeaweedFSCommandTransaction transaction
) : IMediatorOutcomeHandler<ConfigureSeaweedFS, SeaweedFSCommandOutcome>
{
    /// <summary>The reconciler moves a placement too, so only that conflict is repeated, with every check.</summary>
    public Task<SeaweedFSCommandOutcome> HandleAsync(ConfigureSeaweedFS command, CancellationToken cancellationToken) =>
        ResourceDeploymentRevisionRetry.RunAsync(
            ct => AttemptAsync(command, ct),
            outcome => outcome.Value is SeaweedFSCommandError
            {
                Value: ResourceDeploymentMutationError { Value: ResourceDeploymentChanged },
            },
            cancellationToken);

    private async Task<SeaweedFSCommandOutcome> AttemptAsync(
        ConfigureSeaweedFS command,
        CancellationToken cancellationToken)
    {
        var expectedId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted?.SeaweedFSId ??
            throw new InvalidOperationException("An automation actor configures only an instance that it accepted.");
        var instance = await loadInstance(command.TenantId, command.Name, cancellationToken);
        if (instance is null || instance.Id != expectedId)
            return new SeaweedFSCommandError(new SeaweedFSNameNotFound(command.Name));
        if (command.ExpectedVersions?.Contains(new ResourceVersion(instance.Id, instance.Revision)) == false)
            return new SeaweedFSCommandError(new SeaweedFSRevisionChanged(instance.Id));
        if (instance.Lifecycle is not (PreparedSeaweedFSLifecycle or ActiveSeaweedFSLifecycle))
            return new SeaweedFSCommandError(new SeaweedFSUpdateUnavailable(instance.Id));

        var metadata = authorizedNames.Resolve(
            command,
            new MetadataPostgresReference(command.MetadataPostgres, command.Accepted?.MetadataPostgresId),
            actors.Current);
        if (metadata is SeaweedFSReferenceUnavailable noPostgres)
            return new SeaweedFSCommandError(noPostgres);
        var postgresId = (metadata.Value as AuthorizedMetadataPostgres)?.Id;
        if (!KeepsMetadata(instance, postgresId))
            return new SeaweedFSCommandError(new SeaweedFSMetadataChangeNotAllowed(instance.Id));

        if (await loadSinglePlacement(
                new ResourceDeploymentPlanningRequest(
                    instance.TenantId,
                    SeaweedFSResourceDeployment.ResourceType,
                    instance.Id),
                cancellationToken) is not { } placement)
            return new SeaweedFSCommandError(
                new ResourceDeploymentMutationError(new ResourceDeploymentPlacementUnavailable(instance.Id)));

        return await transaction.RunAsync(
            instance,
            async (session, token) =>
            {
                if (await reloadInstance(instance, session, token) is not { } current)
                    return command.ExpectedVersions is null
                        ? new SeaweedFSCommandError(new SeaweedFSUpdateConflict(instance.Id))
                        : new SeaweedFSCommandError(new SeaweedFSRevisionChanged(instance.Id));

                var activated = await provisioning.ActivateAsync(
                    new SeaweedFSActivation(
                        current,
                        command.Tags,
                        placement.DeploymentId,
                        placement.Revision,
                        placement.Compute.ComputeProfileId,
                        postgresId),
                    session,
                    token);
                if (activated is not PlacedSeaweedFS active)
                    return activated;

                var changes = SeaweedFSAudit.TagChanges(current, active.Instance);
                return changes.Count == 0
                    ? active
                    : active with
                    {
                        AuditEntry = SeaweedFSAudit.Entry(active.Instance, SeaweedFSAudit.Updated, changes),
                    };
            },
            cancellationToken);
    }

    /// <summary>
    ///     A named cluster must be the one that the instance was created with. An active instance already has its database,
    ///     so a change of tags does not name the cluster and needs no permission on it.
    /// </summary>
    private static bool KeepsMetadata(SeaweedFSService instance, string? postgresId)
    {
        var stored = (instance.Spec.Metadata as ExistingPostgresSeaweedFSMetadata)?.PostgresId;
        return stored == postgresId || (postgresId is null && instance.IsActive);
    }
}
