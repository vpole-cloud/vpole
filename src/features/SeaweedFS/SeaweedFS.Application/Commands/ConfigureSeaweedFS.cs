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
///     Changes the tags of an instance, and activates it when it was only prepared. Everything else is fixed at creation:
///     when the command gives it, it must be the current value. With expected versions, the instance changes only while it
///     has one of them. An activation claims the metadata database, so it must name the cluster in <see cref="MetadataPostgres" />.
/// </summary>
[RequiresTenantPermission(SeaweedFSPermissions.Write)]
public sealed record ConfigureSeaweedFS(
    string TenantId,
    string Name,
    ImmutableHashSet<string> Tags,
    string? MetadataPostgres = null,
    SeaweedFSMode? Mode = null,
    SeaweedFSStorageSpec? Storage = null,
    string? ComputeProfile = null,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    AcceptedSeaweedFSConfiguration? Accepted = null
) : IMediatorRequest<SeaweedFSCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<SeaweedFSService>,
    ITenantMultiResourceOperation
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
    public ConfigureSeaweedFSValidator()
    {
        RuleFor(command => command.Tags).SeaweedFSTags();
        RuleFor(command => command.Storage!.Profile).NotEmpty().When(command => command.Storage is not null);
    }
}

internal sealed class ConfigureSeaweedFSHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadSeaweedFSByName loadInstance,
    ReloadSeaweedFS reloadInstance,
    LoadResourceDeployment loadPlacement,
    LoadSinglePlacement loadSinglePlacement,
    SeaweedFSReferenceResolver references,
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
        var authorizedId = authorizedNames.IdOf(command, actors.Current);
        var expectedId = authorizedId ?? command.Accepted?.SeaweedFSId ??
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
            return new SeaweedFSCommandError(
                new SeaweedFSFixedFieldChanged(instance.Id, SeaweedFSFixedField.MetadataPostgres));

        if (await loadSinglePlacement(
                new ResourceDeploymentPlanningRequest(
                    instance.TenantId,
                    SeaweedFSResourceDeployment.ResourceType,
                    instance.Id),
                cancellationToken) is not { } placement)
            return new SeaweedFSCommandError(
                new ResourceDeploymentMutationError(new ResourceDeploymentPlacementUnavailable(instance.Id)));

        if (await references.FindFixedChangeAsync(
                instance,
                placement.Compute.ComputeProfileId,
                new GivenSeaweedFSFixedFields(command.Mode, command.Storage, command.ComputeProfile),
                cancellationToken) is { } changed)
            return new SeaweedFSCommandError(new SeaweedFSFixedFieldChanged(instance.Id, changed));

        // A user who saves the same tags changes nothing. A Git run sends the command only when its plan found a
        // difference, which can also be in the placement or the claimed database, so it always writes.
        var kept = authorizedId is not null && instance.IsActive && instance.Tags.SetEquals(command.Tags)
            ? await loadPlacement(
                new LoadResourceDeploymentRequest(
                    instance.TenantId,
                    SeaweedFSResourceDeployment.ResourceType,
                    instance.Id),
                cancellationToken: cancellationToken)
            : null;

        return await transaction.RunAsync(
            instance,
            async (session, token) =>
            {
                if (await reloadInstance(instance, session, token) is not { } current)
                    return command.ExpectedVersions is null
                        ? new SeaweedFSCommandError(new SeaweedFSUpdateConflict(instance.Id))
                        : new SeaweedFSCommandError(new SeaweedFSRevisionChanged(instance.Id));

                if (kept is not null)
                    return await provisioning.KeepAsync(current, kept, session, token);

                var activated = await provisioning.ActivateAsync(
                    new SeaweedFSActivation(current, command.Tags, SeaweedFSApplyTarget.Of(placement), postgresId),
                    session,
                    token);
                if (activated is not PlacedSeaweedFS active)
                    return activated;

                // Git configures every instance that it prepared, so that step alone is not worth a record. A user who
                // starts a prepared instance did something, even with the same tags.
                var changes = SeaweedFSAudit.TagChanges(current, active.Instance);
                return changes.Count == 0 && authorizedId is null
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
