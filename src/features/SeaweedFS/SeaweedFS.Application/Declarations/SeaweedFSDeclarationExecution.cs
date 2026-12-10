// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Postgres.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Events;
using Pole.Features.Secrets.Contracts;
using static Pole.Features.SeaweedFS.Application.Declarations.SeaweedFSDeclarations;
using static Pole.Features.SeaweedFS.Application.Declarations.SeaweedFSPlanning;

namespace Pole.Features.SeaweedFS.Application.Declarations;

/// <summary>
/// Prepare creates an inert instance with a deferred placement and its administrator credential. Configure activates
/// the placement, claims any existing metadata database and applies the managed tags.
/// </summary>
internal sealed class SeaweedFSDeclarationExecution(
    IMongoCollection<SeaweedFSService> resources,
    IGitOpsMutations git,
    MongoRunTransaction transactions,
    SeaweedFSDeclarationPlanner planner,
    IQuotaAdmissionExecutor quotas,
    IResourceRegistrar registrar,
    CreateResourceDeployment createPlacement,
    RequestResourceDeploymentSetApply applyPlacements,
    PersistCreatedSeaweedFS persistCreated,
    PrepareManagedSecret prepareSecret,
    CreateBoundManagedSecret createSecret,
    ClaimPostgresManagedDatabase claimMetadata,
    StoreOutboxWrites outbox,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public async Task<GitOperationResult> ApplyAsync(GitOperation operation, CancellationToken ct)
    {
        if (operation.Phase is not (DeclarationPhase.Prepare or DeclarationPhase.Configure) ||
            operation.Plan.Decision is not (CreateDeclarationPlan or UpdateDeclarationPlan))
            return await BlockAsync(operation, SeaweedFSDeclarationError.UnexpectedOperation, ct);

        var loaded = await transactions.InvokeOutcomeAsync<ReadSeaweedFSPlanningOutcome>(
            async (tx, token) => tx.Commit(await planner.ReadPlanningAsync(operation.Input, tx.Session, token)),
            ct);
        if (loaded is DeclarationReadBlocked blocked)
            return await BlockAsync(operation, blocked.Failure, ct);
        var dependencies = (SeaweedFSPlanningDependencies)loaded.Value;

        var spec = DeclarationJson.Read<SeaweedFSDeclaration>(operation.Declaration.Spec);
        var domainSpec = new SeaweedFSSpec(
            spec.DomainMode,
            new SeaweedFSStorage(spec.Storage.SizeGb, dependencies.Storage.Storage.ProfileId),
            dependencies.MetadataPostgresId is { } postgresId
                ? new ExistingPostgresSeaweedFSMetadata(postgresId)
                : spec.DomainMode == SeaweedFSMode.SingleNode
                    ? new EmbeddedSeaweedFSMetadata()
                    : new DedicatedPostgresSeaweedFSMetadata());
        var compute = dependencies.Compute.Compute;
        var quota = SeaweedFSQuotaInput.Create(domainSpec, compute.Requests.CpuMillis, compute.Requests.MemoryMi);

        // A new instance needs its administrator credential encrypted before the transaction starts.
        PreparedManagedSecret? adminSecret = null;
        if (dependencies.Current is null)
        {
            var prepared = await prepareSecret(
                SeaweedFSCredentials.Prepare(
                    operation.Context.TenantId,
                    ObjectId.GenerateNewId().ToString(),
                    SeaweedFSCredentials.AdminOwner(operation.ResourceId),
                    1,
                    ManagedSecretSharingPolicy.OwnerOnly),
                ct);
            if (prepared is not PreparedManagedSecret secret)
                return await BlockAsync(operation, SeaweedFSDeclarationError.CredentialUnavailable, ct);
            adminSecret = secret;
        }

        // Topology and compute are immutable, so an existing instance keeps its quota charge.
        QuotaMutation<SeaweedFSQuotaInput> mutation = dependencies.Current is null
            ? new CreateQuotaMutation<SeaweedFSQuotaInput>(quota)
            : new UpdateQuotaMutation<SeaweedFSQuotaInput>(Charged(dependencies.Current), Charged(dependencies.Current));
        var result = await quotas.ExecuteOutcomeAsync(
            new ExecuteQuotaAdmissionRequest<SeaweedFSQuotaInput, GitOperationResult>(
                TenantId: operation.Context.TenantId,
                ResourceKey: SeaweedFSQuotaResourceKey.Create(operation.ResourceId),
                Mutation: mutation,
                QuotaError: _ => Rejected(operation.ResourceId, SeaweedFSDeclarationError.QuotaUnavailable),
                MutationCallback: async (tx, token) =>
                {
                    var rejected = await git.BeginAsync(operation, tx.Session, token);
                    if (rejected is not null)
                        return tx.Abort(rejected);

                    // Begin increments the planning fence; continue from the authoritative document.
                    var authoritative = await resources.Find(
                            tx.Session,
                            SeaweedFSFilters.ById(operation.Context.TenantId, operation.ResourceId))
                        .FirstOrDefaultAsync(token);
                    if (authoritative?.Revision != dependencies.Current?.Revision)
                        return tx.Abort(
                            new GitOperationResult(operation.ResourceId, new DeclarationPreconditionsChanged()));

                    var execution = new SeaweedFSExecution(
                        operation,
                        spec,
                        dependencies with { Current = authoritative });
                    var outcome = operation.Phase == DeclarationPhase.Prepare && authoritative is null
                        ? await PrepareAsync(execution, domainSpec, quota, adminSecret!, tx.Session, token)
                        : operation.Phase == DeclarationPhase.Configure && authoritative is not null
                            ? await ConfigureAsync(execution, tx.Session, token)
                            : new GitOperationResult(operation.ResourceId, new DeclarationPreconditionsChanged());
                    if (!outcome.Applied)
                        return tx.Abort(outcome);

                    var completed = await git.CompleteAsync(
                        new CompleteGitOperationRequest(operation, outcome),
                        tx.Session,
                        token);
                    return completed.Applied ? tx.Commit(completed) : tx.Abort(completed);
                }),
            cancellationToken: ct);

        return result.Applied || result.Failure is DeclarationPreconditionsChanged or StaleGitExecution
            ? result
            : await BlockAsync(operation, result.Failure!, ct);
    }

    private async Task<GitOperationResult> PrepareAsync(
        SeaweedFSExecution execution,
        SeaweedFSSpec domainSpec,
        SeaweedFSQuotaInput quota,
        PreparedManagedSecret adminSecret,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var (operation, spec, dependencies) = execution;
        var resource = SeaweedFSFactory.Create(
            operation.Context.TenantId,
            operation.Declaration.Address.Name,
            dependencies.Scope.ResourceGroupId,
            domainSpec,
            spec.Tags.ToImmutableHashSet(StringComparer.Ordinal),
            adminSecret.SecretId,
            new SeaweedFSQuotaCharge(quota.CpuMillis, quota.MemoryMi, quota.Instances, quota.StorageGb),
            operation.ResourceId,
            prepared: true);
        if (await persistCreated(session, resource, ct) is SeaweedFSServiceNameAlreadyExists)
            return Rejected(resource.Id, SeaweedFSDeclarationError.ExplicitAdoptionRequired);

        if (await registrar.RegisterAsync(
                new RegisterResourceRequest(
                    resource.TenantId,
                    resource.ResourceGroupId,
                    new ResourceRegistrationDescriptor(ResourceType, resource.Id, resource.Name)),
                session,
                ct) is ResourceRegistrationMutationError)
            return Rejected(resource.Id, SeaweedFSDeclarationError.ResourceRegistrationUnavailable);

        var target = dependencies.Target.Target;
        var created = await createPlacement(
            new CreateResourceDeploymentRequest(
                ObjectId.GenerateNewId().ToString(),
                resource.TenantId,
                ResourceType,
                resource.Id,
                resource.ResourceGroupId,
                dependencies.Scope.IsolationScopeId,
                new ResolvedResourceDeploymentTarget(target.Id, target.WorkloadConfiguration.Revision, null),
                dependencies.Compute.Compute.ToResourceDeploymentConfiguration(),
                StorageConfiguration(dependencies.Storage.Storage),
                ResourcePlacementCapability.SingleTarget,
                FixedReplicas: Replicas(resource.Spec.Mode),
                DeferredActivation: true,
                PinnedCompute: true,
                StoragePolicyRevision: dependencies.Storage.PolicyRevision),
            session,
            ct);
        if (created is not PlacementSummaryDto placement)
            return Rejected(resource.Id, SeaweedFSDeclarationError.PlacementUnavailable);

        var secret = await createSecret(
            new CreateBoundManagedSecretRequest(
                adminSecret,
                resource.ResourceGroupId,
                placement.IsolationScopeId,
                placement.DeploymentId),
            session,
            ct);
        if (secret is not ManagedSecretMutationSucceeded)
            return Rejected(resource.Id, SeaweedFSDeclarationError.CredentialUnavailable);

        await appendAuditRecord(
            SeaweedFSAudit.Record(
                resource,
                SeaweedFSAudit.Created,
                SeaweedFSAudit.GitOps(operation.Context.SourceId, operation.Context.RunId),
                SeaweedFSAudit.CreationChanges(
                    resource,
                    dependencies.Storage.Storage.DisplayName,
                    dependencies.Compute.Compute.DisplayName)),
            session,
            ct);
        return new GitOperationResult(resource.Id, Changed: true);
    }

    private async Task<GitOperationResult> ConfigureAsync(
        SeaweedFSExecution execution,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var (operation, spec, dependencies) = execution;
        var current = dependencies.Current!;
        var activating = !current.IsActive;
        var next = current.ActivatePrepared(spec.Tags.ToImmutableHashSet(StringComparer.Ordinal));
        var placement = dependencies.Placements!.Items[0];

        var applied = await applyPlacements(
            new ResourceDeploymentSetApplyRequest(
                current.TenantId,
                ResourceType,
                current.Id,
                next.Revision,
                [
                    new ResourceDeploymentSetApplyItem(
                        placement.DeploymentId,
                        placement.Revision,
                        new ComputeProfileReference(
                            placement.Compute.ComputeProfileId,
                            placement.Compute.ComputeProfileRevision),
                        new PreserveIngress(),
                        dependencies.Compute.Compute.ToResourceDeploymentConfiguration(),
                        FixedReplicas: Replicas(current.Spec.Mode),
                        PinnedCompute: true),
                ]),
            session,
            ct);
        if (applied is ResourceDeploymentMutationError
            {
                Value: ResourceDeploymentChanged or ResourceDeploymentComputeConfigurationChanged,
            })
            return new GitOperationResult(current.Id, new DeclarationPreconditionsChanged());
        if (applied is not MutatedResourceDeployments)
            return Rejected(current.Id, SeaweedFSDeclarationError.PlacementUnavailable);

        // The claim requires the activated consumer placement written above; a repeated claim is idempotent.
        if (current.Spec.Metadata is ExistingPostgresSeaweedFSMetadata metadata &&
            await ClaimMetadataAsync(current, metadata, placement, session, ct) is { } claimRejected)
            return claimRejected;

        if (!await git.AuthorizeAsync(
                new AuthorizeGitResourceMutationRequest(current.TenantId, Kind, current.Id, operation.Context),
                session,
                ct))
            return new GitOperationResult(current.Id, new GitDeclarationOwnershipConflict());
        var replaced = await resources.ReplaceOneAsync(
            session,
            SeaweedFSFilters.AtRevision(current),
            next,
            cancellationToken: ct);
        if (replaced.ModifiedCount != 1)
            return new GitOperationResult(current.Id, new DeclarationPreconditionsChanged());

        await outbox(
            session,
            [
                SeaweedFSInstanceChanges.Changed(
                    next,
                    activating ? SeaweedFSChangeOperations.Activated : SeaweedFSChangeOperations.Updated,
                    null)
            ],
            ct);
        // Activation applies the configuration recorded at creation; only a tag change is recorded.
        var changes = SeaweedFSAudit.TagChanges(current, next);
        if (changes.Count > 0)
            await appendAuditRecord(
                SeaweedFSAudit.Record(
                    next,
                    SeaweedFSAudit.Updated,
                    SeaweedFSAudit.GitOps(operation.Context.SourceId, operation.Context.RunId),
                    changes),
                session,
                ct);
        return new GitOperationResult(current.Id, Changed: true);
    }

    private async Task<GitOperationResult?> ClaimMetadataAsync(
        SeaweedFSService service,
        ExistingPostgresSeaweedFSMetadata metadata,
        ResourceDeploymentPlanningItem placement,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var claimed = await claimMetadata(
            new ClaimPostgresManagedDatabaseRequest(
                service.TenantId,
                metadata.PostgresId,
                new PostgresManagedDatabaseOwner(ResourceType.Value, service.Id),
                new PostgresManagedDatabasePlacement(
                    service.ResourceGroupId,
                    placement.IsolationScopeId,
                    placement.DeploymentTargetId),
                "filer"),
            session,
            ct);
        return claimed switch
        {
            PostgresManagedDatabaseReference reference when reference.PostgresClusterId == metadata.PostgresId => null,
            PostgresManagedDatabaseReference or PostgresManagedDatabaseChanged => new GitOperationResult(
                service.Id,
                new DeclarationPreconditionsChanged()),
            PostgresManagedDatabaseIneligible => Rejected(
                service.Id,
                SeaweedFSDeclarationError.MetadataPostgresIneligible),
            PostgresManagedDatabaseUnavailable => Rejected(
                service.Id,
                SeaweedFSDeclarationError.MetadataPostgresUnavailable),
            PostgresManagedDatabaseProtectionUnavailable => Rejected(
                service.Id,
                SeaweedFSDeclarationError.CredentialUnavailable),
        };
    }

    private static SeaweedFSQuotaInput Charged(SeaweedFSService service) => new(
        service.QuotaCharge.CpuMillis,
        service.QuotaCharge.MemoryMi,
        service.QuotaCharge.Instances,
        service.QuotaCharge.StorageGb);

    private static GitOperationResult Rejected(string resourceId, SeaweedFSDeclarationError reason) =>
        new(resourceId, new SeaweedFSDeclarationRejected(reason));

    private Task<GitOperationResult> BlockAsync(
        GitOperation operation,
        SeaweedFSDeclarationError reason,
        CancellationToken ct) => BlockAsync(operation, new SeaweedFSDeclarationRejected(reason), ct);

    private Task<GitOperationResult> BlockAsync(
        GitOperation operation,
        IDeclarationFailure failure,
        CancellationToken ct) => git.ExecuteAsync(
        operation,
        (_, _) => Task.FromResult(new GitOperationResult(operation.ResourceId, failure)),
        ct);

    private sealed record SeaweedFSExecution(
        GitOperation Operation,
        SeaweedFSDeclaration Spec,
        SeaweedFSPlanningDependencies Dependencies
    );
}
