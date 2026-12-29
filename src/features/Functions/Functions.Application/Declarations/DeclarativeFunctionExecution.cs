// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Actors;
using Pole.Database;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Mediator;

namespace Pole.Features.Functions.Application.Declarations;

/// <summary>Turns an operation of a Git run into the shared command and its answer into the operation's result.</summary>
internal sealed class FunctionDeclarationExecution(
    IGitOperationCommands commands,
    MongoRunTransaction transactions,
    FunctionDeclarationPlanning planning,
    IMediator mediator
)
{
    public Task<GitOperationResult> ApplyAsync(GitOperation operation, CancellationToken ct) =>
        commands.RunAsync(operation, token => SendAsync(operation, token), ct);

    private async Task<GitOperationResult> SendAsync(GitOperation operation, CancellationToken ct)
    {
        if (operation.Phase is not (DeclarationPhase.Prepare or DeclarationPhase.Configure) ||
            operation.Plan.Decision is not (CreateDeclarationPlan or UpdateDeclarationPlan))
            return Rejected(operation, FunctionDeclarationError.UnexpectedOperation);

        var loaded = await transactions.InvokeOutcomeAsync<ReadFunctionPlanningOutcome>(
            async (tx, token) => tx.Commit(await planning.ReadPlanningAsync(operation.Input, tx.Session, token)),
            ct);
        if (loaded is DeclarationReadBlocked blocked)
            return new GitOperationResult(operation.ResourceId, blocked.Failure);
        var accepted = (FunctionPlanningDependencies)loaded.Value;

        // The app appeared or disappeared after the plan was made.
        if (operation.Phase == DeclarationPhase.Prepare != accepted.Current is null)
            return new GitOperationResult(operation.ResourceId, new DeclarationPreconditionsChanged());

        return await mediator.Send(ToCommand(operation, accepted), ct) switch
        {
            FunctionCommandOutcome outcome => outcome switch
            {
                FunctionAppSaved => new GitOperationResult(operation.ResourceId, Changed: true),
                FunctionCommandError error => Failed(operation, error),
            },
            // The operation's actor covers exactly this command, so the pipeline has no reason to refuse it.
            PipelineRejected => Rejected(operation, FunctionDeclarationError.UnexpectedOperation),
        };
    }

    private static IMediatorRequest<FunctionCommandOutcome> ToCommand(
        GitOperation operation,
        FunctionPlanningDependencies accepted)
    {
        var tenantId = operation.Context.TenantId;
        var name = operation.Declaration.Address.Name;
        var declaration = FunctionDeclarationJson.Read(operation.Declaration.Spec);
        return operation.Phase == DeclarationPhase.Prepare
            ? new PrepareFunctionApp(
                tenantId,
                name,
                declaration.FunctionRoute,
                declaration.ResourceGroup,
                declaration.Resources,
                new AcceptedFunctionReferences(
                    operation.ResourceId,
                    accepted.Scope.ResourceGroupId,
                    accepted.Scope.IsolationScopeId,
                    accepted.Target.Target.Id,
                    accepted.Compute.ComputeProfileId))
            : new ConfigureFunctionApp(
                tenantId,
                name,
                FunctionDeclarationJson.CommandSpec(declaration),
                declaration.Tags.ToImmutableHashSet(StringComparer.Ordinal),
                declaration.Placement.ComputeProfile,
                Accepted: new AcceptedFunctionConfiguration(
                    operation.ResourceId,
                    accepted.Compute.ComputeProfileId,
                    FunctionDeclarationJson.SecretIds(declaration, accepted.SecretReferences)));
    }

    private static GitOperationResult Failed(GitOperation operation, FunctionCommandError error) => error switch
    {
        ActorDeclined declined => ((GitActorDeclined)declined).Result,
        FunctionAppNameNotFound or FunctionAppVersionChanged or FunctionAppRevisionChanged
            or ResourceDeploymentMutationError
            {
                Value: ResourceDeploymentChanged or ResourceDeploymentComputeConfigurationChanged,
            } => new GitOperationResult(operation.ResourceId, new DeclarationPreconditionsChanged()),
        FunctionAppGitOwnedConfiguration => new GitOperationResult(
            operation.ResourceId,
            new GitDeclarationOwnershipConflict()),
        FunctionSecretReferenceRejected rejected => new GitOperationResult(
            operation.ResourceId,
            new FunctionDeclarationSecretRejected(rejected.Reason)),
        FunctionAppNameTaken => Rejected(operation, FunctionDeclarationError.ExplicitAdoptionRequired),
        FunctionRouteTaken => Rejected(operation, FunctionDeclarationError.FunctionRouteUnavailable),
        FunctionAppHasPendingRevision => Rejected(operation, FunctionDeclarationError.PendingRevision),
        FunctionAppIsDeleting => Rejected(operation, FunctionDeclarationError.ResourceDeleting),
        FunctionAppConfigurationUnavailable => Rejected(operation, FunctionDeclarationError.ConfigurationUnavailable),
        FunctionReferenceUnavailable unavailable => Rejected(
            operation,
            unavailable.Reference switch
            {
                FunctionReference.IsolationScope => FunctionDeclarationError.IsolationScopeUnavailable,
                FunctionReference.ComputeProfile => FunctionDeclarationError.ComputeProfileUnavailable,
                _ => throw new ArgumentOutOfRangeException(nameof(error)),
            }),
        DeploymentTargetNewWorkloadAdmissionError => Rejected(
            operation,
            FunctionDeclarationError.DeploymentTargetUnavailable),
        ComputeProfileResolutionError => Rejected(operation, FunctionDeclarationError.ComputeProfileUnavailable),
        ResourceRegistrationMutationError => Rejected(
            operation,
            FunctionDeclarationError.ResourceRegistrationUnavailable),
        CreateResourceDeploymentError or ResourceDeploymentMutationError or FunctionAppResourceDeploymentMissing =>
            Rejected(operation, FunctionDeclarationError.PlacementUnavailable),
        QuotaExecutionError => Rejected(operation, FunctionDeclarationError.QuotaUnavailable),
        // Only a removal has these answers.
        FunctionAppConnectionsNotConfirmed or FunctionSecretBindingRemovalRequired or FunctionAppDeletionChanged =>
            Rejected(operation, FunctionDeclarationError.UnexpectedOperation),
    };

    private static GitOperationResult Rejected(GitOperation operation, FunctionDeclarationError reason) => new(
        operation.ResourceId,
        new FunctionDeclarationRejected(reason));
}
