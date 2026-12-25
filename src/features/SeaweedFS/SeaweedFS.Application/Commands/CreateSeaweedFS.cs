// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using MongoDB.Bson;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Mediator;

namespace Pole.Features.SeaweedFS.Application.Commands;

/// <summary>Creates an active instance in one step. <see cref="MetadataPostgres" /> names an existing cluster.</summary>
[RequiresTenantPermission(SeaweedFSPermissions.Write)]
public sealed record CreateSeaweedFS(
    string TenantId,
    string Name,
    string ResourceGroup,
    SeaweedFSMode Mode,
    SeaweedFSStorageSpec Storage,
    ImmutableHashSet<string> Tags,
    SeaweedFSPlacementSpec? Placement = null,
    string? MetadataPostgres = null
) : IMediatorRequest<SeaweedFSCommandOutcome>, ITenantResourceCommand, ITenantResourceGroupByNameTarget,
    ITenantMultiResourceOperation
{
    string ITenantResourceCommand.ResourceKind => SeaweedFSResourceDeployment.GitOpsKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceGroupByNameTarget.ResourceGroupName => ResourceGroup;

    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets =>
        MetadataPostgresTarget.Of(MetadataPostgres);
}

public sealed class CreateSeaweedFSValidator : AbstractValidator<CreateSeaweedFS>
{
    public CreateSeaweedFSValidator()
    {
        RuleFor(command => command.Name)
            .Must(SeaweedFSName.IsValid)
            .WithMessage(
                "Name must start with a lowercase letter, end with a letter or digit, and contain only lowercase " +
                $"letters, digits and hyphens (maximum {SeaweedFSName.MaximumLength} characters).");
        RuleFor(command => command.ResourceGroup).NotEmpty();
        RuleFor(command => command.Tags).SeaweedFSTags();
        RuleFor(command => command.Mode).IsInEnum();
        RuleFor(command => command.MetadataPostgres)
            .Must((command, name) => name is null || command.Mode == SeaweedFSMode.Replicated)
            .OverridePropertyName("Metadata.PostgresCluster")
            .WithMessage("Existing Postgres metadata requires Replicated mode.");
        RuleFor(command => command.Storage).NotNull();
        When(
            command => command.Storage is not null,
            () =>
            {
                RuleFor(command => command.Storage.SizeGb).InclusiveBetween(1, SeaweedFSStorage.MaximumSizeGb);
                RuleFor(command => command.Storage.Profile).NotEmpty();
            });
    }
}

internal sealed class CreateSeaweedFSHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    SeaweedFSReferenceResolver references,
    SeaweedFSProvisioning provisioning,
    SeaweedFSCommandTransaction transaction
) : IMediatorOutcomeHandler<CreateSeaweedFS, SeaweedFSCommandOutcome>
{
    public async Task<SeaweedFSCommandOutcome> HandleAsync(
        CreateSeaweedFS command,
        CancellationToken cancellationToken)
    {
        var groupId = authorizedNames.IdOf(command, actors.Current) ??
            throw new InvalidOperationException(
                $"An automation actor creates an instance through {nameof(PrepareSeaweedFS)}, with the IDs it accepted.");
        var metadata = authorizedNames.Resolve(
            command,
            new MetadataPostgresReference(command.MetadataPostgres),
            actors.Current);
        if (metadata is SeaweedFSReferenceUnavailable noPostgres)
            return new SeaweedFSCommandError(noPostgres);
        var postgresId = (metadata.Value as AuthorizedMetadataPostgres)?.Id;

        var resolved = await references.ResolveAsync(
            new NamedSeaweedFSReferences(
                command.TenantId,
                groupId,
                command.Placement ?? new SeaweedFSPlacementSpec(),
                command.Storage),
            cancellationToken);
        if (resolved is SeaweedFSCommandError unavailable)
            return unavailable;
        var selected = (SelectedSeaweedFSReferences)resolved.Value;

        var drafted = await provisioning.DraftAsync(
            new NewSeaweedFS(
                command.TenantId,
                command.Name,
                ObjectId.GenerateNewId().ToString(),
                command.Mode,
                command.Tags,
                postgresId),
            selected,
            cancellationToken);
        if (drafted is SeaweedFSCommandError notDrafted)
            return notDrafted;
        var draft = (SeaweedFSDraft)drafted.Value;

        return await transaction.CreateAsync(
            draft,
            async (session, token) =>
            {
                var prepared = await provisioning.PrepareAsync(draft, session, token);
                if (prepared is not PlacedSeaweedFS placement)
                    return prepared;

                var activated = await provisioning.ActivateAsync(
                    new SeaweedFSActivation(
                        draft.Instance,
                        command.Tags,
                        SeaweedFSApplyTarget.Of(placement.Placement),
                        postgresId),
                    session,
                    token);
                return activated is PlacedSeaweedFS active
                    ? active with { AuditEntry = placement.AuditEntry }
                    : activated;
            },
            cancellationToken);
    }
}
