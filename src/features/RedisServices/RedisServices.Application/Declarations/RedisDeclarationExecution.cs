// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Actors;
using Pole.Database;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Quotas.Contracts;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Lifecycle;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Mediator;
using static Pole.Features.RedisServices.Application.Declarations.RedisPlanning;

namespace Pole.Features.RedisServices.Application.Declarations;

/// <summary>
///     Sends the command of a planned operation, with the IDs that Git accepted for its names, and translates the
///     outcome. The command itself decides and writes; it runs as the scope's Git actor.
/// </summary>
internal sealed class RedisDeclarationExecution(
    IGitOperationCommands commands,
    MongoRunTransaction transactions,
    RedisDeclarationPlanner planner,
    IMediator mediator
)
{
    public Task<GitOperationResult> ApplyAsync(GitOperation operation, CancellationToken ct) =>
        commands.RunAsync(operation, token => SendAsync(operation, token), ct);

    private async Task<GitOperationResult> SendAsync(GitOperation operation, CancellationToken ct)
    {
        if (operation.Phase is not (DeclarationPhase.Prepare or DeclarationPhase.Configure) ||
            operation.Plan.Decision is not (CreateDeclarationPlan or UpdateDeclarationPlan))
            return Rejected(operation, RedisDeclarationError.UnexpectedOperation);

        var loaded = await transactions.InvokeOutcomeAsync<ReadRedisPlanningOutcome>(
            async (tx, token) => tx.Commit(await planner.ReadPlanningAsync(operation.Input, tx.Session, token)),
            ct);
        if (loaded is DeclarationReadBlocked blocked)
            return new GitOperationResult(operation.ResourceId, blocked.Failure);
        var accepted = (RedisPlanningDependencies)loaded.Value;

        // The service appeared or disappeared after the plan was made.
        if (operation.Phase == DeclarationPhase.Prepare != accepted.Current is null)
            return new GitOperationResult(operation.ResourceId, new DeclarationPreconditionsChanged());

        var sent = await mediator.Send(ToCommand(operation, accepted), ct);
        return sent switch
        {
            RedisCommandOutcome outcome => outcome switch
            {
                RedisSaved => new GitOperationResult(operation.ResourceId, Changed: true),
                RedisCommandError error => Failed(operation, error),
            },
            // The operation's actor covers exactly this command, so the pipeline has no reason to refuse it.
            PipelineRejected => Rejected(operation, RedisDeclarationError.UnexpectedOperation),
        };
    }

    private static IMediatorRequest<RedisCommandOutcome> ToCommand(
        GitOperation operation,
        RedisPlanningDependencies accepted)
    {
        var tenantId = operation.Context.TenantId;
        var name = operation.Declaration.Address.Name;
        var spec = DeclarationJson.Read<RedisDeclaration>(operation.Declaration.Spec);
        var tags = spec.Tags.ToImmutableHashSet(StringComparer.Ordinal);
        return operation.Phase == DeclarationPhase.Prepare
            ? new PrepareRedis(
                tenantId,
                name,
                spec.ResourceGroup,
                spec.Storage.SizeGb,
                tags,
                new AcceptedRedisReferences(
                    operation.ResourceId,
                    accepted.Scope.ResourceGroupId,
                    accepted.Scope.IsolationScopeId,
                    accepted.Target.Target.Id,
                    accepted.Compute.ComputeProfileId,
                    accepted.Storage.Configuration.StorageProfileId))
            : new ConfigureRedis(
                tenantId,
                name,
                tags,
                spec.Placement.ComputeProfile,
                Accepted: new AcceptedRedisConfiguration(operation.ResourceId, accepted.Compute.ComputeProfileId));
    }

    private static GitOperationResult Failed(GitOperation operation, RedisCommandError error) => error switch
    {
        ActorDeclined declined => ((GitActorDeclined)declined).Result,
        RedisNameNotFound or RedisRevisionChanged or RedisUpdateConflict or ResourceDeploymentMutationError
        {
            Value: ResourceDeploymentChanged or ResourceDeploymentComputeConfigurationChanged,
        } => new GitOperationResult(operation.ResourceId, new DeclarationPreconditionsChanged()),
        RedisGitOwnedConfiguration => new GitOperationResult(
            operation.ResourceId,
            new GitDeclarationOwnershipConflict()),
        RedisServiceNameAlreadyExists => Rejected(operation, RedisDeclarationError.ExplicitAdoptionRequired),
        RedisUpdateUnavailable => Rejected(operation, RedisDeclarationError.ResourceDeleting),
        // Only a user can ask for these.
        RedisRestoreUnavailable or RedisEraseUnavailable => Rejected(
            operation,
            RedisDeclarationError.UnexpectedOperation),
        // Only a removal has these answers.
        RedisConnectionsNotConfirmed or RedisSecretBindingRemovalRequired or RedisDeletionConflict
            or RedisDeletionResourceDeploymentMissing => Rejected(operation, RedisDeclarationError.UnexpectedOperation),
        // The plan compares the storage and replaces the service, so the command does not carry it.
        RedisStorageProfileChangeNotAllowed or RedisStorageResizeUnsupported => Rejected(
            operation,
            RedisDeclarationError.UnexpectedOperation),
        RedisReferenceUnavailable unavailable => Rejected(operation, Unavailable(unavailable.Reference)),
        DeploymentTargetNewWorkloadAdmissionError => Rejected(
            operation,
            RedisDeclarationError.DeploymentTargetUnavailable),
        ComputeProfileResolutionError => Rejected(operation, RedisDeclarationError.ComputeProfileUnavailable),
        StorageProfileResolutionError => Rejected(operation, RedisDeclarationError.StorageProfileUnavailable),
        ResourceRegistrationMutationError => Rejected(operation, RedisDeclarationError.ResourceRegistrationUnavailable),
        CreateResourceDeploymentError or ResourceDeploymentMutationError => Rejected(
            operation,
            RedisDeclarationError.PlacementUnavailable),
        QuotaExecutionError => Rejected(operation, RedisDeclarationError.QuotaUnavailable),
    };

    private static RedisDeclarationError Unavailable(RedisReference reference) => reference switch
    {
        RedisReference.IsolationScope => RedisDeclarationError.IsolationScopeUnavailable,
        RedisReference.ComputeProfile => RedisDeclarationError.ComputeProfileUnavailable,
        RedisReference.StorageProfile => RedisDeclarationError.StorageProfileUnavailable,
        _ => throw new ArgumentOutOfRangeException(nameof(reference)),
    };

    private static GitOperationResult Rejected(GitOperation operation, RedisDeclarationError reason) => new(
        operation.ResourceId,
        new RedisDeclarationRejected(reason));
}
