// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Postgres.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Events;
using Pole.Features.Secrets.Contracts;

namespace Pole.Features.SeaweedFS.Application.Commands;

internal sealed record NewSeaweedFS(
    string TenantId,
    string Name,
    string SeaweedFSId,
    SeaweedFSMode Mode,
    ImmutableHashSet<string> Tags,
    string? MetadataPostgresId
);

/// <summary>A new instance and its encrypted administrator key. Nothing is stored yet.</summary>
internal sealed record SeaweedFSDraft(
    SeaweedFSService Instance,
    SelectedSeaweedFSReferences References,
    PreparedManagedSecret AdminKey
);

internal union DraftSeaweedFSOutcome(SeaweedFSDraft, SeaweedFSCommandError);

internal sealed record PlacedSeaweedFS(
    SeaweedFSService Instance,
    PlacementSummaryDto Placement,
    ActorAuditEntry? AuditEntry = null,
    bool Changed = true,
    LostResourceConnections? LostConnections = null
);

internal union SeaweedFSStepOutcome(PlacedSeaweedFS, SeaweedFSCommandError);

internal union ApplySeaweedFSPlacementOutcome(PlacementSummaryDto, SeaweedFSCommandError);

internal sealed record SeaweedFSActivation(
    SeaweedFSService Current,
    ImmutableHashSet<string> Tags,
    SeaweedFSApplyTarget Target,
    string? MetadataPostgresId
);

/// <summary>The next revision of an instance, for the placement as it was read.</summary>
internal sealed record SeaweedFSChange(
    SeaweedFSService Current,
    SeaweedFSService Replacement,
    SeaweedFSApplyTarget Target,
    string Operation,
    string? MetadataPostgresId = null
);

/// <summary>The two steps that create an instance. A user's command runs both; Git runs each in an operation of its own.</summary>
internal sealed class SeaweedFSProvisioning(
    PrepareManagedSecret encryptSecret,
    CreateBoundManagedSecret createSecret,
    PersistCreatedSeaweedFS persistCreated,
    PersistConfiguredSeaweedFS persistConfigured,
    IResourceRegistrar registrar,
    RecordResourceRetention recordRetention,
    CreateResourceDeployment createPlacement,
    RequestResourceDeploymentSetApply applyPlacements,
    ClaimPostgresManagedDatabase claimPostgres,
    IGitOwnership git
)
{
    /// <summary>Encryption can call another service, so it is finished before the transaction starts.</summary>
    public async Task<DraftSeaweedFSOutcome> DraftAsync(
        NewSeaweedFS request,
        SelectedSeaweedFSReferences selected,
        CancellationToken cancellationToken)
    {
        var encrypted = await encryptSecret(
            SeaweedFSCredentials.Prepare(
                request.TenantId,
                ObjectId.GenerateNewId().ToString(),
                SeaweedFSCredentials.AdminOwner(request.SeaweedFSId),
                1,
                ManagedSecretSharingPolicy.OwnerOnly),
            cancellationToken);
        if (encrypted is ManagedSecretEncryptionUnavailable unavailable)
            return new SeaweedFSCommandError(unavailable);
        var adminKey = (PreparedManagedSecret)encrypted.Value;

        var spec = new SeaweedFSSpec(
            request.Mode,
            new SeaweedFSStorage(selected.StorageSizeGb, selected.Storage.ProfileId),
            request.MetadataPostgresId is { } postgresId ? new ExistingPostgresSeaweedFSMetadata(postgresId) :
            request.Mode == SeaweedFSMode.SingleNode ? new EmbeddedSeaweedFSMetadata() :
            new DedicatedPostgresSeaweedFSMetadata());
        var usage = SeaweedFSQuotaInput.Create(
            spec,
            selected.Compute.Requests.CpuMillis,
            selected.Compute.Requests.MemoryMi);
        return new SeaweedFSDraft(
            SeaweedFSFactory.Create(
                request.TenantId,
                request.Name,
                selected.ResourceGroupId,
                spec,
                request.Tags,
                adminKey.SecretId,
                new SeaweedFSQuotaCharge(usage.CpuMillis, usage.MemoryMi, usage.Instances, usage.StorageGb),
                request.SeaweedFSId,
                prepared: true),
            selected,
            adminKey);
    }

    /// <summary>The instance exists and may be referred to, but its placement stays inactive.</summary>
    public async Task<SeaweedFSStepOutcome> PrepareAsync(
        SeaweedFSDraft draft,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var (instance, selected, adminKey) = draft;
        if (await persistCreated(session, instance, cancellationToken) is SeaweedFSServiceNameAlreadyExists nameExists)
            return new SeaweedFSCommandError(nameExists);

        if (await registrar.RegisterAsync(
                new RegisterResourceRequest(
                    instance.TenantId,
                    instance.ResourceGroupId,
                    new ResourceRegistrationDescriptor(
                        SeaweedFSResourceDeployment.ResourceType,
                        instance.Id,
                        instance.Name)),
                session,
                cancellationToken) is ResourceRegistrationMutationError registrationError)
            return new SeaweedFSCommandError(registrationError);

        var target = selected.Target;
        var created = await createPlacement(
            new CreateResourceDeploymentRequest(
                ObjectId.GenerateNewId().ToString(),
                instance.TenantId,
                SeaweedFSResourceDeployment.ResourceType,
                instance.Id,
                instance.ResourceGroupId,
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
                FixedReplicas: SeaweedFSResourceDeployment.Replicas(instance.Spec.Mode),
                ResourceRevision: instance.Revision,
                DeferredActivation: true,
                StorageSizeGb: selected.StorageSizeGb),
            session,
            cancellationToken);
        if (created is CreateResourceDeploymentError placementError)
            return new SeaweedFSCommandError(placementError);
        var placement = (PlacementSummaryDto)created.Value;

        return await createSecret(
                new CreateBoundManagedSecretRequest(
                    adminKey,
                    instance.ResourceGroupId,
                    placement.IsolationScopeId,
                    placement.DeploymentId),
                session,
                cancellationToken) switch
            {
                ManagedSecretMutationSucceeded => new PlacedSeaweedFS(
                    instance,
                    placement,
                    SeaweedFSAudit.Entry(
                        instance,
                        SeaweedFSAudit.Created,
                        SeaweedFSAudit.CreationChanges(
                            instance,
                            selected.Storage.DisplayName,
                            selected.Compute.DisplayName))),
                ManagedSecretUnavailable error => new SeaweedFSCommandError(error),
                ManagedSecretChanged error => new SeaweedFSCommandError(error),
                ManagedSecretReferenceRejected error => new SeaweedFSCommandError(error),
                ManagedSecretEncryptionUnavailable error => new SeaweedFSCommandError(error),
            };
    }

    /// <summary>The instance gets its tags and metadata database, and its placement is reconciled.</summary>
    public Task<SeaweedFSStepOutcome> ActivateAsync(
        SeaweedFSActivation activation,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => ApplyAsync(
        new SeaweedFSChange(
            activation.Current,
            activation.Current.ActivatePrepared(activation.Tags),
            activation.Target,
            activation.Current.IsActive ? SeaweedFSChangeOperations.Updated : SeaweedFSChangeOperations.Activated,
            activation.MetadataPostgresId),
        session,
        cancellationToken);

    /// <summary>A deleted instance runs again with the data and quota that it kept.</summary>
    public async Task<SeaweedFSStepOutcome> RestoreAsync(
        SeaweedFSService current,
        SeaweedFSApplyTarget target,
        DateTime now,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var restored = await ApplyAsync(
            new SeaweedFSChange(current, current.Restore(now), target, SeaweedFSChangeOperations.Restored),
            session,
            cancellationToken);
        if (restored is PlacedSeaweedFS)
            await recordRetention(
                new RecordResourceRetentionRequest(
                    current.TenantId,
                    SeaweedFSResourceDeployment.ResourceType,
                    current.Id,
                    KeptUntilUtc: null),
                session,
                cancellationToken);
        return restored;
    }

    /// <summary>The instance already is what the command asks for. Only the owner may say so of an instance of Git.</summary>
    public async Task<SeaweedFSStepOutcome> KeepAsync(
        SeaweedFSService current,
        PlacementSummaryDto placement,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => await git.AllowsApplyAsync(
        new GitOwnedResourceRequest(current.TenantId, SeaweedFSResourceDeployment.GitOpsKind, current.Id),
        session,
        cancellationToken)
        ? new PlacedSeaweedFS(current, placement, Changed: false)
        : new SeaweedFSCommandError(new SeaweedFSGitOwnedConfiguration(current.Id));

    /// <summary>The placement is reconciled to this revision, so the runtime follows the lifecycle of the instance.</summary>
    public async Task<ApplySeaweedFSPlacementOutcome> ApplyPlacementAsync(
        SeaweedFSService instance,
        SeaweedFSApplyTarget target,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => await applyPlacements(
            new ResourceDeploymentSetApplyRequest(
                instance.TenantId,
                SeaweedFSResourceDeployment.ResourceType,
                instance.Id,
                instance.Revision,
                [
                    new ResourceDeploymentSetApplyItem(
                        target.DeploymentId,
                        target.DeploymentRevision,
                        target.Compute,
                        new PreserveIngress(),
                        FixedReplicas: SeaweedFSResourceDeployment.Replicas(instance.Spec.Mode)),
                ]),
            session,
            cancellationToken) switch
        {
            MutatedResourceDeployments applied => applied.Placements.Single(),
            ResourceDeploymentMutationError error => new SeaweedFSCommandError(error),
        };

    private async Task<SeaweedFSStepOutcome> ApplyAsync(
        SeaweedFSChange change,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var (current, replacement, target, operation, metadataPostgresId) = change;
        var applied = await ApplyPlacementAsync(replacement, target, session, cancellationToken);
        if (applied is SeaweedFSCommandError notApplied)
            return notApplied;
        var placement = (PlacementSummaryDto)applied.Value;

        // Postgres accepts only a consumer whose placement is active, so the claim follows the apply above.
        if (metadataPostgresId is { } postgresId &&
            await ClaimMetadataAsync(current, postgresId, placement, session, cancellationToken) is { } notClaimed)
            return notClaimed;

        return await persistConfigured(
                new SeaweedFSConfiguration(current, replacement, operation),
                session,
                cancellationToken) switch
            {
                SeaweedFSConfigured => new PlacedSeaweedFS(replacement, placement),
                SeaweedFSUpdateConflict conflict => new SeaweedFSCommandError(conflict),
                SeaweedFSGitOwnedConfiguration owned => new SeaweedFSCommandError(owned),
            };
    }

    /// <summary>A repeated claim of the same instance changes nothing.</summary>
    private async Task<SeaweedFSCommandError?> ClaimMetadataAsync(
        SeaweedFSService instance,
        string postgresId,
        PlacementSummaryDto placement,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var claimed = await claimPostgres(
            new ClaimPostgresManagedDatabaseRequest(
                instance.TenantId,
                postgresId,
                new PostgresManagedDatabaseOwner(SeaweedFSResourceDeployment.ResourceType.Value, instance.Id),
                new PostgresManagedDatabasePlacement(
                    instance.ResourceGroupId,
                    placement.IsolationScopeId,
                    placement.DeploymentTargetId),
                "filer"),
            session,
            cancellationToken);
        return claimed switch
        {
            PostgresManagedDatabaseReference reference when reference.PostgresClusterId == postgresId =>
                (SeaweedFSCommandError?)null,
            PostgresManagedDatabaseReference => new SeaweedFSCommandError(new PostgresManagedDatabaseChanged()),
            PostgresManagedDatabaseUnavailable error => new SeaweedFSCommandError(error),
            PostgresManagedDatabaseIneligible error => new SeaweedFSCommandError(error),
            PostgresManagedDatabaseChanged error => new SeaweedFSCommandError(error),
            PostgresManagedDatabaseProtectionUnavailable error => new SeaweedFSCommandError(error),
        };
    }
}
