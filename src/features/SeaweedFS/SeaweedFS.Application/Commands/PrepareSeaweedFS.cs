// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Domain;
using Pole.Mediator;

namespace Pole.Features.SeaweedFS.Application.Commands;

/// <summary>The IDs that a plan accepted for the names of a declaration.</summary>
public sealed record AcceptedSeaweedFSReferences(
    string SeaweedFSId,
    string ResourceGroupId,
    string IsolationScopeId,
    string DeploymentTargetId,
    string ComputeProfileId,
    string StorageProfileId,
    string? MetadataPostgresId = null
);

/// <summary>
///     Creates an instance that other resources can refer to but that does not run yet. <see cref="ConfigureSeaweedFS" />
///     activates it.
/// </summary>
[RequiresTenantPermission(SeaweedFSPermissions.Write)]
public sealed record PrepareSeaweedFS(
    string TenantId,
    string Name,
    string ResourceGroup,
    SeaweedFSMode Mode,
    int StorageSizeGb,
    ImmutableHashSet<string> Tags,
    AcceptedSeaweedFSReferences Accepted,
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

internal sealed class PrepareSeaweedFSHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    SeaweedFSReferenceResolver references,
    SeaweedFSProvisioning provisioning,
    SeaweedFSCommandTransaction transaction
) : IMediatorOutcomeHandler<PrepareSeaweedFS, SeaweedFSCommandOutcome>
{
    public async Task<SeaweedFSCommandOutcome> HandleAsync(
        PrepareSeaweedFS command,
        CancellationToken cancellationToken)
    {
        // A user gets the group and the cluster that their role was just checked for, whatever IDs the command carries.
        // Git has no role in a group, so for it the IDs that its plan accepted count.
        var groupId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted.ResourceGroupId;
        var metadata = authorizedNames.Resolve(
            command,
            new MetadataPostgresReference(command.MetadataPostgres, command.Accepted.MetadataPostgresId),
            actors.Current);
        if (metadata is SeaweedFSReferenceUnavailable noPostgres)
            return new SeaweedFSCommandError(noPostgres);

        var resolved = await references.ResolveAcceptedAsync(
            command.TenantId,
            command.Accepted with { ResourceGroupId = groupId },
            command.StorageSizeGb,
            cancellationToken);
        if (resolved is SeaweedFSCommandError unavailable)
            return unavailable;

        var drafted = await provisioning.DraftAsync(
            new NewSeaweedFS(
                command.TenantId,
                command.Name,
                command.Accepted.SeaweedFSId,
                command.Mode,
                command.Tags,
                (metadata.Value as AuthorizedMetadataPostgres)?.Id),
            (SelectedSeaweedFSReferences)resolved.Value,
            cancellationToken);
        if (drafted is SeaweedFSCommandError notDrafted)
            return notDrafted;
        var draft = (SeaweedFSDraft)drafted.Value;

        return await transaction.CreateAsync(
            draft,
            (session, token) => provisioning.PrepareAsync(draft, session, token),
            cancellationToken);
    }
}
