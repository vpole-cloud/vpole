// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Quotas.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Declarations;
using Pole.Features.RedisServices.Application.Lifecycle;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Mediator;

namespace Pole.Features.RedisServices.Application.Commands;

/// <summary>The service and the connections that the approved Git plan removes.</summary>
public sealed record AcceptedRedisRemoval(
    string RedisId,
    IReadOnlyList<ResourceConnectionPlanningVersion> Connections
);

/// <summary>
///     Starts the deletion of a service with its data and connections. A user confirms the connections with the value
///     that <c>GET /redis-services/{name}/deletion</c> returns; Git with the versions in its approved plan. A service that
///     is already being deleted stays as it is.
/// </summary>
[RequiresTenantPermission(RedisServicesPermissions.Delete)]
public sealed record DeleteRedis(
    string TenantId,
    string Name,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    string? ConfirmedConnections = null,
    AcceptedRedisRemoval? Accepted = null
) : IMediatorRequest<RedisCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<Redis>
{
    string ITenantResourceCommand.ResourceKind => DeclarativeRedisProvider.ResourceKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Remove;
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public sealed class DeleteRedisValidator : AbstractValidator<DeleteRedis>
{
    public DeleteRedisValidator() => RuleFor(command => command.ConfirmedConnections).MaximumLength(100);
}

internal sealed class DeleteRedisHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadRedisByName loadRedis,
    ReloadRedis reloadRedis,
    LoadResourceDeployment loadPlacement,
    LoadSinglePlacement loadSinglePlacement,
    LoadResourceDeletionConfirmation loadConfirmation,
    BeginRedisDeletion beginDeletion,
    RequestResourceDeploymentDeletion deletePlacement,
    RedisCommandTransaction transaction,
    TimeProvider clock
) : IMediatorOutcomeHandler<DeleteRedis, RedisCommandOutcome>
{
    public async Task<RedisCommandOutcome> HandleAsync(DeleteRedis command, CancellationToken cancellationToken)
    {
        var expectedId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted?.RedisId ??
            throw new InvalidOperationException("An automation actor deletes only a service that it accepted.");
        var redis = await loadRedis(command.TenantId, command.Name, cancellationToken);
        if (redis is null || redis.Id != expectedId)
            return new RedisCommandError(new RedisNameNotFound(command.Name));
        if (command.ExpectedVersions?.Contains(new ResourceVersion(redis.Id, redis.Revision)) == false)
            return new RedisCommandError(new RedisRevisionChanged(redis.Id));
        if (redis.Lifecycle is DeletingRedisLifecycle)
            return await loadPlacement(
                new LoadResourceDeploymentRequest(redis.TenantId, RedisResourceDeployment.ResourceType, redis.Id),
                cancellationToken: cancellationToken) is { } deleting
                ? await transaction.RunUnchangedAsync(new PlacedRedis(redis, deleting), cancellationToken)
                : new RedisCommandError(new RedisDeletionResourceDeploymentMissing(redis.Id));

        if (await loadSinglePlacement(
                new ResourceDeploymentPlanningRequest(redis.TenantId, RedisResourceDeployment.ResourceType, redis.Id),
                cancellationToken) is not { } placement)
            return new RedisCommandError(
                new ResourceDeploymentMutationError(new ResourceDeploymentPlacementUnavailable(redis.Id)));

        return await transaction.RunAsync(
            new RedisUsageChange(
                redis,
                new DeleteQuotaMutation<RedisQuotaInput>(
                    RedisQuotaInput.Create(
                        placement.Compute.Requests.CpuMillis,
                        placement.Compute.Requests.MemoryMi,
                        redis.Spec.Storage.SizeGb))),
            async (session, token) =>
            {
                if (await reloadRedis(redis, session, token) is not { } current)
                    return command.ExpectedVersions is null
                        ? new RedisCommandError(new RedisDeletionConflict(redis.Id))
                        : new RedisCommandError(new RedisRevisionChanged(redis.Id));

                if (command.Accepted is null && command.ConfirmedConnections != await loadConfirmation(
                        new ResourceDeletionConnectionsRequest(
                            current.TenantId,
                            RedisResourceDeployment.ResourceType,
                            current.Id),
                        session,
                        token))
                    return new RedisCommandError(new RedisConnectionsNotConfirmed(current.Id));

                var deletion = new RedisDeletion(
                    current,
                    current.BeginDeletion(clock.GetUtcNow().UtcDateTime),
                    command.Accepted?.Connections);
                return await beginDeletion(deletion, session, token) switch
                {
                    RedisDeletionStarted => await DeletePlacementAsync(
                        deletion,
                        placement.Compute.ComputeProfileId,
                        session,
                        token),
                    RedisSecretBindingRemovalRequired bindings => new RedisCommandError(bindings),
                    RedisGitOwnedConfiguration owned => new RedisCommandError(owned),
                    RedisDeletionConflict conflict => new RedisCommandError(conflict),
                };
            },
            cancellationToken);
    }

    private async Task<RedisStepOutcome> DeletePlacementAsync(
        RedisDeletion deletion,
        string computeProfileId,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => await deletePlacement(
            new ResourceDeploymentMutationRequest(
                deletion.Current.TenantId,
                RedisResourceDeployment.ResourceType,
                deletion.Current.Id,
                new ComputeProfileReference(computeProfileId)),
            session,
            cancellationToken) switch
        {
            PlacementSummaryDto placed => new PlacedRedis(
                deletion.Replacement,
                placed,
                RedisAudit.Entry(deletion.Current, RedisAudit.DeletionRequested)),
            ResourceDeploymentMutationError error => new RedisCommandError(error),
        };
}
