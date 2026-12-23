// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using MongoDB.Bson;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Quotas.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Declarations;
using Pole.Features.RedisServices.Domain;
using Pole.Mediator;

namespace Pole.Features.RedisServices.Application.Commands;

/// <summary>
///     Creates a service that is ready to run. It takes the steps of <see cref="PrepareRedis" /> and
///     <see cref="ConfigureRedis" /> in one transaction, so both ways of creating a service end in the same state.
/// </summary>
[RequiresTenantPermission(RedisServicesPermissions.Write)]
public sealed record CreateRedis(
    string TenantId,
    string Name,
    string ResourceGroup,
    RedisStorageSpec Storage,
    ImmutableHashSet<string> Tags,
    RedisPlacementSpec? Placement = null
) : IMediatorRequest<RedisCommandOutcome>, ITenantResourceCommand, ITenantResourceGroupByNameTarget
{
    string ITenantResourceCommand.ResourceKind => DeclarativeRedisProvider.ResourceKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceGroupByNameTarget.ResourceGroupName => ResourceGroup;
}

public sealed class CreateRedisValidator : AbstractValidator<CreateRedis>
{
    public CreateRedisValidator()
    {
        RuleFor(command => command.Name)
            .Must(RedisName.IsValid)
            .WithMessage(
                "Name must start with a lowercase letter, end with a letter or digit, and contain only lowercase " +
                $"letters, digits and hyphens (maximum {RedisName.MaximumLength} characters).");
        RuleFor(command => command.ResourceGroup).NotEmpty();
        RuleFor(command => command.Tags).NotNull();
        RuleFor(command => command.Storage).NotNull();
        When(
            command => command.Storage is not null,
            () =>
            {
                RuleFor(command => command.Storage.SizeGb).InclusiveBetween(1, 1000);
                RuleFor(command => command.Storage.Profile).NotEmpty();
            });
    }
}

internal sealed class CreateRedisHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    RedisReferenceResolver references,
    RedisProvisioning provisioning,
    RedisCommandTransaction transaction
) : IMediatorOutcomeHandler<CreateRedis, RedisCommandOutcome>
{
    public async Task<RedisCommandOutcome> HandleAsync(CreateRedis command, CancellationToken cancellationToken)
    {
        var groupId = authorizedNames.IdOf(command, actors.Current) ??
            throw new InvalidOperationException(
                $"An automation actor creates a service through {nameof(PrepareRedis)}, with the IDs it accepted.");
        var resolved = await references.ResolveAsync(
            new NamedRedisReferences(
                command.TenantId,
                groupId,
                command.Placement ?? new RedisPlacementSpec(),
                command.Storage),
            cancellationToken);
        if (resolved is RedisCommandError unavailable)
            return unavailable;
        var selected = (SelectedRedisReferences)resolved.Value;

        var prepared = provisioning.New(
            command.TenantId,
            command.Name,
            ObjectId.GenerateNewId().ToString(),
            command.Tags,
            selected);
        return await transaction.RunAsync(
            new RedisUsageChange(prepared, new CreateQuotaMutation<RedisQuotaInput>(selected.QuotaInput)),
            async (session, token) =>
            {
                var placed = await provisioning.PrepareAsync(prepared, selected, session, token);
                if (placed is not PlacedRedis placement)
                    return placed;

                var activated = await provisioning.ActivateAsync(
                    new RedisActivation(
                        prepared,
                        command.Tags,
                        placement.Placement.DeploymentId,
                        placement.Placement.DeploymentRevision,
                        selected.Compute.ComputeProfileId),
                    session,
                    token);
                return activated is PlacedRedis active ? active with { AuditEntry = placement.AuditEntry } : activated;
            },
            cancellationToken);
    }
}
