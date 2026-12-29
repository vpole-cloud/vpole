// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Declarations;
using Pole.Features.Functions.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Mediator;

namespace Pole.Features.Functions.Application.Commands;

/// <summary>The IDs that an actor's plan already accepted, so the command never looks a name up.</summary>
public sealed record AcceptedFunctionReferences(
    string FunctionAppId,
    string ResourceGroupId,
    string? IsolationScopeId,
    string DeploymentTargetId,
    string ComputeProfileId
);

/// <summary>
///     First half of a creation: the app exists and others may refer to it, but it runs nothing.
///     <see cref="ConfigureFunctionApp" /> gives it its first revision.
/// </summary>
[RequiresTenantPermission(FunctionsPermissions.Write)]
public sealed record PrepareFunctionApp(
    string TenantId,
    string Name,
    string FunctionRoute,
    string ResourceGroup,
    FunctionResources Resources,
    AcceptedFunctionReferences Accepted
) : IMediatorRequest<FunctionCommandOutcome>, ITenantResourceCommand, ITenantResourceGroupByNameTarget
{
    string ITenantResourceCommand.ResourceKind => FunctionDeclarations.Kind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceGroupByNameTarget.ResourceGroupName => ResourceGroup;
}

internal sealed class PrepareFunctionAppHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    FunctionReferenceResolver references,
    FunctionProvisioning provisioning,
    FunctionCommandTransaction transaction
) : IMediatorOutcomeHandler<PrepareFunctionApp, FunctionCommandOutcome>
{
    public async Task<FunctionCommandOutcome> HandleAsync(
        PrepareFunctionApp command,
        CancellationToken cancellationToken)
    {
        // A user gets the group that their role was just checked for, whatever ID the command carries.
        var groupId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted.ResourceGroupId;
        var resolved = await references.ResolveAcceptedAsync(
            command.TenantId,
            command.Accepted with { ResourceGroupId = groupId },
            cancellationToken);
        if (resolved is FunctionCommandError unavailable)
            return unavailable;

        var preparation = new FunctionPreparation(
            command.TenantId,
            command.Accepted.FunctionAppId,
            command.Name,
            command.FunctionRoute,
            command.Resources,
            (SelectedFunctionReferences)resolved.Value);
        return await transaction.RunAsync(
            new FunctionUsageChange(
                command.TenantId,
                command.Accepted.FunctionAppId,
                new CreateQuotaMutation<FunctionQuotaAllocation>(FunctionQuotaAllocation.Prepared)),
            (session, token) => provisioning.PrepareAsync(preparation, session, token),
            cancellationToken);
    }
}
