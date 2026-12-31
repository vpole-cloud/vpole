// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Declarations;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;

namespace Pole.Features.RedisServices.Application.Commands;

/// <summary>A service written in the open transaction. Without an audit entry, no recorded field changed.</summary>
internal sealed record PlacedRedis(
    Redis Redis,
    PlacementSummaryDto Placement,
    ActorAuditEntry? AuditEntry = null,
    bool Changed = true,
    LostResourceConnections? LostConnections = null
);

internal union RedisStepOutcome(PlacedRedis, RedisCommandError);

internal union ApplyRedisPlacementOutcome(PlacementSummaryDto, RedisCommandError);

/// <summary>The placement as it was read, with the compute profile that it has.</summary>
internal sealed record RedisApplyTarget(
    string DeploymentId,
    long DeploymentRevision,
    string ComputeProfileId
)
{
    public static RedisApplyTarget Of(ResourceDeploymentPlanningItem placement) => new(
        placement.DeploymentId,
        placement.Revision,
        placement.Compute.ComputeProfileId);
}

/// <summary>Without a replacement, the placement keeps its compute profile.</summary>
internal sealed record RedisActivation(
    Redis Current,
    ImmutableHashSet<string> Tags,
    string DeploymentId,
    long DeploymentRevision,
    string ComputeProfileId,
    ResourceDeploymentComputeConfiguration? ReplacementCompute = null
);

/// <summary>
///     The two steps of a new service. Each writes the service, its registration, its placement and its event in the
///     caller's transaction.
/// </summary>
internal sealed class RedisProvisioning(
    PersistCreatedRedis persistCreated,
    PersistUpdatedRedis persistUpdated,
    IResourceRegistrar registrar,
    RecordResourceRetention recordRetention,
    CreateResourceDeployment createPlacement,
    RequestResourceDeploymentSetApply applyPlacements,
    IGitOwnership git
)
{
    public Redis New(
        string tenantId,
        string name,
        string redisId,
        ImmutableHashSet<string> tags,
        SelectedRedisReferences selected) => RedisFactory.Create(
        tenantId,
        name,
        selected.ResourceGroupId,
        new RedisSpec(new Storage(selected.StorageSizeGb, selected.Storage.ProfileId)),
        RedisFactory.DefaultCreateOptions with
        {
            Id = redisId,
            Tags = tags,
            Lifecycle = new PreparedRedisLifecycle(),
        });

    /// <summary>The service exists and may be referred to, but its placement stays inactive.</summary>
    public async Task<RedisStepOutcome> PrepareAsync(
        Redis prepared,
        SelectedRedisReferences selected,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (await persistCreated(session, prepared, cancellationToken) is RedisServiceNameAlreadyExists nameExists)
            return new RedisCommandError(nameExists);

        if (await registrar.RegisterAsync(
                new RegisterResourceRequest(
                    prepared.TenantId,
                    prepared.ResourceGroupId,
                    new ResourceRegistrationDescriptor(
                        RedisResourceDeployment.ResourceType,
                        prepared.Id,
                        prepared.Name)),
                session,
                cancellationToken) is ResourceRegistrationMutationError registrationError)
            return new RedisCommandError(registrationError);

        var target = selected.Target;
        var created = await createPlacement(
            new CreateResourceDeploymentRequest(
                ObjectId.GenerateNewId().ToString(),
                prepared.TenantId,
                RedisResourceDeployment.ResourceType,
                prepared.Id,
                prepared.ResourceGroupId,
                selected.IsolationScopeId,
                new ResolvedResourceDeploymentTarget(
                    target.Id,
                    target.WorkloadConfiguration.Revision,
                    target.WorkloadConfiguration.Ingress is { } ingress
                        ? ResourceDeploymentIngressConfiguration.Create(
                            ingress.IngressClassName,
                            ingress.ClusterIssuerName,
                            ingress.PublicBaseDomain,
                            [])
                        : null),
                selected.Compute.ToResourceDeploymentConfiguration(),
                new ResourceDeploymentStorageConfiguration(
                    selected.Storage.ProfileId,
                    selected.Storage.StorageClassName),
                ResourcePlacementCapability.SingleTarget,
                ResourceRevision: prepared.Revision,
                DeferredActivation: true,
                StorageSizeGb: selected.StorageSizeGb),
            session,
            cancellationToken);
        if (created is CreateResourceDeploymentError placementError)
            return new RedisCommandError(placementError);

        return new PlacedRedis(
            prepared,
            (PlacementSummaryDto)created.Value,
            RedisAudit.Entry(
                prepared,
                RedisAudit.Created,
                RedisAudit.CreationChanges(prepared, selected.Storage.DisplayName, selected.Compute.DisplayName)));
    }

    /// <summary>The service gets its tags and compute profile, and its placement is reconciled.</summary>
    public Task<RedisStepOutcome> ActivateAsync(
        RedisActivation activation,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => ApplyAsync(
        new RedisUpdate(activation.Current, activation.Current.ActivatePrepared(activation.Tags)),
        new RedisApplyTarget(activation.DeploymentId, activation.DeploymentRevision, activation.ComputeProfileId),
        activation.ReplacementCompute,
        session,
        cancellationToken);

    /// <summary>A deleted service is active again, and its placement starts it with the kept volume.</summary>
    public async Task<RedisStepOutcome> RestoreAsync(
        Redis current,
        RedisApplyTarget target,
        DateTime nowUtc,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var restored = await ApplyAsync(
            new RedisUpdate(current, current.Restore(nowUtc)),
            target,
            replacementCompute: null,
            session,
            cancellationToken);
        if (restored is PlacedRedis)
            await recordRetention(
                new RecordResourceRetentionRequest(
                    current.TenantId,
                    RedisResourceDeployment.ResourceType,
                    current.Id,
                    KeptUntilUtc: null),
                session,
                cancellationToken);
        return restored;
    }

    /// <summary>
    ///     The placement is reconciled to this revision. The runtime follows the lifecycle: an active service runs, a
    ///     deleted one stops. Every request has a higher generation than the ones before it.
    /// </summary>
    public async Task<ApplyRedisPlacementOutcome> ApplyPlacementAsync(
        Redis redis,
        RedisApplyTarget target,
        ResourceDeploymentComputeConfiguration? replacementCompute,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => await applyPlacements(
            new ResourceDeploymentSetApplyRequest(
                redis.TenantId,
                RedisResourceDeployment.ResourceType,
                redis.Id,
                redis.Revision,
                [
                    new ResourceDeploymentSetApplyItem(
                        target.DeploymentId,
                        target.DeploymentRevision,
                        new ComputeProfileReference(target.ComputeProfileId),
                        new PreserveIngress(),
                        replacementCompute,
                        FixedReplicas: 1),
                ]),
            session,
            cancellationToken) switch
        {
            MutatedResourceDeployments applied => applied.Placements.Single(),
            ResourceDeploymentMutationError error => new RedisCommandError(error),
        };

    private async Task<RedisStepOutcome> ApplyAsync(
        RedisUpdate update,
        RedisApplyTarget target,
        ResourceDeploymentComputeConfiguration? replacementCompute,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var applied = await ApplyPlacementAsync(
            update.Replacement,
            target,
            replacementCompute,
            session,
            cancellationToken);
        if (applied is RedisCommandError notApplied)
            return notApplied;

        return await persistUpdated(update, session, cancellationToken) switch
        {
            RedisUpdated => new PlacedRedis(update.Replacement, (PlacementSummaryDto)applied.Value),
            RedisUpdateConflict conflict => new RedisCommandError(conflict),
            RedisGitOwnedConfiguration owned => new RedisCommandError(owned),
        };
    }

    /// <summary>The service already is what the command asks for. Only the owner may say so of a service of Git.</summary>
    public async Task<RedisStepOutcome> KeepAsync(
        Redis current,
        PlacementSummaryDto placement,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => await git.AllowsApplyAsync(
        new GitOwnedResourceRequest(current.TenantId, DeclarativeRedisProvider.ResourceKind, current.Id),
        session,
        cancellationToken)
        ? new PlacedRedis(current, placement, Changed: false)
        : new RedisCommandError(new RedisGitOwnedConfiguration(current.Id));
}
