// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Microsoft.Extensions.Options;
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
using Pole.Retention;

namespace Pole.Features.RedisServices.Application.Commands;

/// <summary>The service and the connections that the approved Git plan removes.</summary>
public sealed record AcceptedRedisRemoval(
    string RedisId,
    IReadOnlyList<ResourceConnectionPlanningVersion> Connections
);

/// <summary>
///     Stops a service, suspends its connections and keeps its data until the deletion deadline. A user confirms the
///     connections with the value that <c>GET /redis-services/{name}/deletion</c> returns; Git with the versions in its
///     approved plan. A service that is already being deleted stays as it is.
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
    RedisProvisioning provisioning,
    RedisCommandTransaction transaction,
    IOptions<DeletedResourceSettings> settings,
    TimeProvider clock
) : IMediatorOutcomeHandler<DeleteRedis, RedisCommandOutcome>
{
    /// <summary>The reconciler moves a placement too, so only that conflict is repeated, with every check.</summary>
    public Task<RedisCommandOutcome> HandleAsync(DeleteRedis command, CancellationToken cancellationToken) =>
        ResourceDeploymentRevisionRetry.RunAsync(
            ct => AttemptAsync(command, ct),
            outcome => outcome.Value is RedisCommandError
            {
                Value: ResourceDeploymentMutationError { Value: ResourceDeploymentChanged },
            },
            cancellationToken);

    private async Task<RedisCommandOutcome> AttemptAsync(DeleteRedis command, CancellationToken cancellationToken)
    {
        var expectedId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted?.RedisId ??
            throw new InvalidOperationException("An automation actor deletes only a service that it accepted.");
        var redis = await loadRedis(command.TenantId, command.Name, cancellationToken);
        if (redis is null || redis.Id != expectedId)
            return new RedisCommandError(new RedisNameNotFound(command.Name));
        if (command.ExpectedVersions?.Contains(new ResourceVersion(redis.Id, redis.Revision)) == false)
            return new RedisCommandError(new RedisRevisionChanged(redis.Id));
        if (redis.IsDeleted)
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
                new UpdateQuotaMutation<RedisQuotaInput>(
                    RedisQuotaInput.Create(
                        placement.Compute.Requests.CpuMillis,
                        placement.Compute.Requests.MemoryMi,
                        redis.Spec.Storage.SizeGb),
                    RedisQuotaInput.Stopped(redis.Spec.Storage.SizeGb))),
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
                    current.BeginDeletion(clock.GetUtcNow().UtcDateTime, settings.Value.Retention),
                    command.Accepted?.Connections);
                return await beginDeletion(deletion, session, token) switch
                {
                    RedisDeletionStarted => await StopAsync(deletion, RedisApplyTarget.Of(placement), session, token),
                    RedisSecretBindingRemovalRequired bindings => new RedisCommandError(bindings),
                    RedisGitOwnedConfiguration owned => new RedisCommandError(owned),
                    RedisDeletionConflict conflict => new RedisCommandError(conflict),
                };
            },
            cancellationToken);
    }

    /// <summary>A prepared service never ran, and applying its placement would only report a failure.</summary>
    private async Task<RedisStepOutcome> StopAsync(
        RedisDeletion deletion,
        RedisApplyTarget target,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var deleted = deletion.Replacement;
        if (deletion.Current.Lifecycle is PreparedRedisLifecycle)
            return await loadPlacement(
                new LoadResourceDeploymentRequest(deleted.TenantId, RedisResourceDeployment.ResourceType, deleted.Id),
                cancellationToken: cancellationToken) is { } prepared
                ? Placed(prepared)
                : new RedisCommandError(new RedisDeletionResourceDeploymentMissing(deleted.Id));

        return await provisioning.ApplyPlacementAsync(
                deleted,
                target,
                replacementCompute: null,
                session,
                cancellationToken) switch
            {
                PlacementSummaryDto applied => Placed(applied),
                RedisCommandError error => error,
            };

        PlacedRedis Placed(PlacementSummaryDto placement) => new(
            deleted,
            placement,
            RedisAudit.Entry(deleted, RedisAudit.DeletionRequested));
    }
}
