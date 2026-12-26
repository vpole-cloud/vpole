// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Actors;
using Pole.Database;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Postgres.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.Secrets.Contracts;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Mediator;

namespace Pole.Features.SeaweedFS.Application.Declarations;

/// <summary>Sends a planned operation as the command that a user's request would send.</summary>
internal sealed class SeaweedFSDeclarationExecution(
    IGitOperationCommands commands,
    MongoRunTransaction transactions,
    SeaweedFSDeclarationPlanner planner,
    IMediator mediator
)
{
    public Task<GitOperationResult> ApplyAsync(GitOperation operation, CancellationToken ct) =>
        commands.RunAsync(operation, token => SendAsync(operation, token), ct);

    private async Task<GitOperationResult> SendAsync(GitOperation operation, CancellationToken ct)
    {
        if (operation.Phase is not (DeclarationPhase.Prepare or DeclarationPhase.Configure) ||
            operation.Plan.Decision is not (CreateDeclarationPlan or UpdateDeclarationPlan))
            return Rejected(operation, SeaweedFSDeclarationError.UnexpectedOperation);

        var loaded = await transactions.InvokeOutcomeAsync<ReadSeaweedFSPlanningOutcome>(
            async (tx, token) => tx.Commit(await planner.ReadPlanningAsync(operation.Input, tx.Session, token)),
            ct);
        if (loaded is DeclarationReadBlocked blocked)
            return new GitOperationResult(operation.ResourceId, blocked.Failure);
        var accepted = (SeaweedFSPlanningDependencies)loaded.Value;

        // The instance appeared or disappeared after the plan was made.
        if (operation.Phase == DeclarationPhase.Prepare != accepted.Current is null)
            return new GitOperationResult(operation.ResourceId, new DeclarationPreconditionsChanged());

        var sent = await mediator.Send(ToCommand(operation, accepted), ct);
        return sent switch
        {
            SeaweedFSCommandOutcome outcome => outcome switch
            {
                SeaweedFSSaved => new GitOperationResult(operation.ResourceId, Changed: true),
                SeaweedFSCommandError error => Failed(operation, error),
            },
            // The operation's actor covers exactly this command, so the pipeline has no reason to refuse it.
            PipelineRejected => Rejected(operation, SeaweedFSDeclarationError.UnexpectedOperation),
        };
    }

    private static IMediatorRequest<SeaweedFSCommandOutcome> ToCommand(
        GitOperation operation,
        SeaweedFSPlanningDependencies accepted)
    {
        var tenantId = operation.Context.TenantId;
        var name = operation.Declaration.Address.Name;
        var spec = DeclarationJson.Read<SeaweedFSDeclaration>(operation.Declaration.Spec);
        var tags = spec.Tags.ToImmutableHashSet(StringComparer.Ordinal);
        return operation.Phase == DeclarationPhase.Prepare
            ? new PrepareSeaweedFS(
                tenantId,
                name,
                spec.ResourceGroup,
                spec.DomainMode,
                spec.Storage.SizeGb,
                tags,
                new AcceptedSeaweedFSReferences(
                    operation.ResourceId,
                    accepted.Scope.ResourceGroupId,
                    accepted.Scope.IsolationScopeId,
                    accepted.Target.Target.Id,
                    accepted.Compute.ComputeProfileId,
                    accepted.Storage.Configuration.StorageProfileId,
                    accepted.MetadataPostgresId),
                spec.Metadata?.PostgresCluster)
            : new ConfigureSeaweedFS(
                tenantId,
                name,
                tags,
                spec.Metadata?.PostgresCluster,
                Accepted: new AcceptedSeaweedFSConfiguration(operation.ResourceId, accepted.MetadataPostgresId));
    }

    private static GitOperationResult Failed(GitOperation operation, SeaweedFSCommandError error) => error switch
    {
        ActorDeclined declined => ((GitActorDeclined)declined).Result,
        SeaweedFSNameNotFound or SeaweedFSRevisionChanged or SeaweedFSUpdateConflict or PostgresManagedDatabaseChanged
            or ResourceDeploymentMutationError
            {
                Value: ResourceDeploymentChanged or ResourceDeploymentComputeConfigurationChanged,
            } => new GitOperationResult(operation.ResourceId, new DeclarationPreconditionsChanged()),
        SeaweedFSGitOwnedConfiguration => new GitOperationResult(
            operation.ResourceId,
            new GitDeclarationOwnershipConflict()),
        SeaweedFSServiceNameAlreadyExists => Rejected(operation, SeaweedFSDeclarationError.ExplicitAdoptionRequired),
        SeaweedFSUpdateUnavailable => Rejected(operation, SeaweedFSDeclarationError.ResourceDeleting),
        // The plan compares the fixed fields and replaces the instance when one differs. Git never restores, and only a
        // removal has connections to confirm.
        SeaweedFSFixedFieldChanged or SeaweedFSRestoreUnavailable or SeaweedFSConnectionsNotConfirmed => Rejected(
            operation,
            SeaweedFSDeclarationError.UnexpectedOperation),
        SeaweedFSReferenceUnavailable unavailable => Rejected(operation, Unavailable(unavailable.Reference)),
        SeaweedFSRuntimeClassUnsupported => Rejected(operation, SeaweedFSDeclarationError.RuntimeClassUnsupported),
        DeploymentTargetNewWorkloadAdmissionError => Rejected(
            operation,
            SeaweedFSDeclarationError.DeploymentTargetUnavailable),
        ComputeProfileResolutionError => Rejected(operation, SeaweedFSDeclarationError.ComputeProfileUnavailable),
        StorageProfileResolutionError => Rejected(operation, SeaweedFSDeclarationError.StorageProfileUnavailable),
        ResourceRegistrationMutationError => Rejected(
            operation,
            SeaweedFSDeclarationError.ResourceRegistrationUnavailable),
        CreateResourceDeploymentError or ResourceDeploymentMutationError => Rejected(
            operation,
            SeaweedFSDeclarationError.PlacementUnavailable),
        PostgresManagedDatabaseUnavailable => Rejected(
            operation,
            SeaweedFSDeclarationError.MetadataPostgresUnavailable),
        PostgresManagedDatabaseIneligible => Rejected(operation, SeaweedFSDeclarationError.MetadataPostgresIneligible),
        PostgresManagedDatabaseProtectionUnavailable or ManagedSecretEncryptionUnavailable
            or ManagedSecretReferenceRejected or ManagedSecretChanged or ManagedSecretUnavailable => Rejected(
                operation,
                SeaweedFSDeclarationError.CredentialUnavailable),
        QuotaExecutionError => Rejected(operation, SeaweedFSDeclarationError.QuotaUnavailable),
    };

    private static SeaweedFSDeclarationError Unavailable(SeaweedFSReference reference) => reference switch
    {
        SeaweedFSReference.IsolationScope => SeaweedFSDeclarationError.IsolationScopeUnavailable,
        SeaweedFSReference.DeploymentTarget => SeaweedFSDeclarationError.DeploymentTargetUnavailable,
        SeaweedFSReference.ComputeProfile => SeaweedFSDeclarationError.ComputeProfileUnavailable,
        SeaweedFSReference.StorageProfile => SeaweedFSDeclarationError.StorageProfileUnavailable,
        SeaweedFSReference.MetadataPostgres => SeaweedFSDeclarationError.MetadataPostgresUnavailable,
        _ => throw new ArgumentOutOfRangeException(nameof(reference)),
    };

    private static GitOperationResult Rejected(GitOperation operation, SeaweedFSDeclarationError reason) => new(
        operation.ResourceId,
        new SeaweedFSDeclarationRejected(reason));
}
