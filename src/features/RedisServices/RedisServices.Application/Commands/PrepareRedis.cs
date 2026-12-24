// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Quotas.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Declarations;
using Pole.Mediator;

namespace Pole.Features.RedisServices.Application.Commands;

/// <summary>The IDs behind the names of a declaration. Git accepted them once, so a reused name cannot replace them.</summary>
public sealed record AcceptedRedisReferences(
    string RedisId,
    string ResourceGroupId,
    string IsolationScopeId,
    string DeploymentTargetId,
    string ComputeProfileId,
    string StorageProfileId
);

/// <summary>
///     The first phase of a declaration: the service and its placement exist, but nothing runs until
///     <see cref="ConfigureRedis" />. Other declared resources may already refer to the service.
/// </summary>
[RequiresTenantPermission(RedisServicesPermissions.Write)]
public sealed record PrepareRedis(
    string TenantId,
    string Name,
    string ResourceGroup,
    int StorageSizeGb,
    ImmutableHashSet<string> Tags,
    AcceptedRedisReferences Accepted
) : IMediatorRequest<RedisCommandOutcome>, ITenantResourceCommand, ITenantResourceGroupByNameTarget
{
    string ITenantResourceCommand.ResourceKind => DeclarativeRedisProvider.ResourceKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceGroupByNameTarget.ResourceGroupName => ResourceGroup;
}

internal sealed class PrepareRedisHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    RedisReferenceResolver references,
    RedisProvisioning provisioning,
    RedisCommandTransaction transaction
) : IMediatorOutcomeHandler<PrepareRedis, RedisCommandOutcome>
{
    public async Task<RedisCommandOutcome> HandleAsync(PrepareRedis command, CancellationToken cancellationToken)
    {
        // Which group gets the service? For a user, the one their role was just checked for, whatever ID the command
        // carries. Git has no role in a group, so for it the one that its plan accepted. Only Git sends this command
        // today; YAML apply (#194) will send it as a user.
        var groupId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted.ResourceGroupId;
        var resolved = await references.ResolveAcceptedAsync(
            command.TenantId,
            command.Accepted with { ResourceGroupId = groupId },
            command.StorageSizeGb,
            cancellationToken);
        if (resolved is RedisCommandError unavailable)
            return unavailable;
        var selected = (SelectedRedisReferences)resolved.Value;

        var prepared = provisioning.New(
            command.TenantId,
            command.Name,
            command.Accepted.RedisId,
            command.Tags,
            selected);
        return await transaction.RunAsync(
            new RedisUsageChange(prepared, new CreateQuotaMutation<RedisQuotaInput>(selected.QuotaInput)),
            (session, token) => provisioning.PrepareAsync(prepared, selected, session, token),
            cancellationToken);
    }
}
