// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Actors;
using Pole.Database;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Domains.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using static Pole.Features.WebServices.Application.Declarations.WebServiceDeclarationRules;

namespace Pole.Features.WebServices.Application.Declarations;

/// <summary>Turns an operation of a Git run into the shared command and its answer into the operation's result.</summary>
internal sealed class WebServiceDeclarationExecution(
    IGitOperationCommands commands,
    MongoRunTransaction transactions,
    WebServicePlanningReader planning,
    IMediator mediator
)
{
    public Task<GitOperationResult> ApplyAsync(GitOperation operation, CancellationToken ct) =>
        commands.RunAsync(operation, token => SendAsync(operation, token), ct);

    private async Task<GitOperationResult> SendAsync(GitOperation operation, CancellationToken ct)
    {
        if (operation.Phase is not (DeclarationPhase.Prepare or DeclarationPhase.Configure) ||
            operation.Plan.Decision is not (CreateDeclarationPlan or UpdateDeclarationPlan))
            return Rejected(operation, WebServiceDeclarationError.UnexpectedOperation);

        var loaded = await transactions.InvokeOutcomeAsync<ReadWebServicePlanningOutcome>(
            async (tx, token) => tx.Commit(
                await planning.ReadExecutionPlanningAsync(operation.Input, tx.Session, token)),
            ct);
        if (loaded is DeclarationReadBlocked blocked)
            return new GitOperationResult(operation.ResourceId, blocked.Failure);
        var accepted = (WebServicePlanningDependencies)loaded.Value;

        // The service appeared or disappeared after the plan was made.
        if (operation.Phase == DeclarationPhase.Prepare != accepted.Current is null)
            return new GitOperationResult(operation.ResourceId, new DeclarationPreconditionsChanged());
        if (accepted.Current is { } current && (current.ResourceGroupId != accepted.Scope.ResourceGroupId ||
                current.IsolationScopeId != accepted.Scope.IsolationScopeId))
            return Rejected(operation, WebServiceDeclarationError.ImmutablePlacementChange);

        return await mediator.Send(ToCommand(operation, accepted), ct) switch
        {
            WebServiceCommandOutcome outcome => outcome switch
            {
                WebServiceSaved => new GitOperationResult(operation.ResourceId, Changed: true),
                WebServiceCommandError error => Failed(operation, error),
            },
            // The operation's actor covers exactly this command, so the pipeline has no reason to refuse it.
            PipelineRejected => Rejected(operation, WebServiceDeclarationError.UnexpectedOperation),
        };
    }

    private static IMediatorRequest<WebServiceCommandOutcome> ToCommand(
        GitOperation operation,
        WebServicePlanningDependencies accepted)
    {
        var tenantId = operation.Context.TenantId;
        var name = operation.Declaration.Address.Name;
        var declaration = DeclarationJson.Read<WebServiceDeclaration>(operation.Declaration.Spec);
        var spec = CommandSpec(declaration, accepted);
        var tags = declaration.Tags.ToImmutableHashSet(StringComparer.Ordinal);
        if (operation.Phase == DeclarationPhase.Prepare)
            return new PrepareWebService(
                tenantId,
                name,
                declaration.ResourceGroup,
                spec,
                tags,
                declaration.FixedReplicas,
                declaration.Placement.ComputeProfile,
                new AcceptedWebServiceReferences(
                    operation.ResourceId,
                    accepted.Scope.ResourceGroupId,
                    accepted.Scope.IsolationScopeId,
                    accepted.Target.Target.Id,
                    accepted.Compute.ComputeProfileId,
                    accepted.BuildConfigurationId));

        return new ConfigureWebService(
            tenantId,
            name,
            spec,
            tags,
            declaration.Exposure == PublicExposure ? WebServiceExposureMode.Public : WebServiceExposureMode.Private,
            declaration.FixedReplicas,
            declaration.Placement.ComputeProfile,
            Accepted: new AcceptedWebServiceConfiguration(
                operation.ResourceId,
                accepted.Compute.ComputeProfileId,
                Ids(
                    declaration.SecretEnvironment,
                    reference => reference.Secret,
                    variable => accepted.References[variable].SecretId),
                Ids(
                    declaration.ConnectionEnvironment ?? [],
                    reference => reference.Connection,
                    variable => accepted.ConnectionReferences![variable].ConnectionId)));
    }

    private static WebServiceCommandSpec CommandSpec(
        WebServiceDeclaration declaration,
        WebServicePlanningDependencies accepted) => new(
        declaration.Image is DeclaredContainerImage image
            ? new WebServiceImageReference(image.Server, image.Name, image.Tag)
            : null,
        new WebServiceConfiguration(
            declaration.Environment,
            declaration.Ports,
            declaration.SecretEnvironment.ToImmutableDictionary(
                pair => pair.Key,
                pair => new WebServiceSecretKey(pair.Value.Secret, pair.Value.Key)),
            // A manifest without this field leaves the connections as they are.
            declaration.ConnectionEnvironment?.ToImmutableDictionary(
                pair => pair.Key,
                pair => new WebServiceConnectionValue(
                    pair.Value.Connection,
                    pair.Value.ValueKind,
                    pair.Value.ConfigurationKey))),
        declaration.Autoscaling,
        declaration.Probes,
        declaration.InternetAccess,
        declaration.Metrics,
        declaration.Command,
        declaration.Args,
        declaration.UserId);

    /// <summary>The accepted ID of every name. Several variables may use one Secret or connection.</summary>
    private static ImmutableDictionary<string, string> Ids<TReference>(
        ImmutableDictionary<string, TReference> declared,
        Func<TReference, string> name,
        Func<string, string> acceptedId) => declared.GroupBy(pair => name(pair.Value), StringComparer.Ordinal)
        .ToImmutableDictionary(group => group.Key, group => acceptedId(group.First().Key), StringComparer.Ordinal);

    private static GitOperationResult Failed(GitOperation operation, WebServiceCommandError error) => error switch
    {
        ActorDeclined declined => ((GitActorDeclined)declined).Result,
        WebServiceNameNotFound or WebServiceVersionChanged or WebServiceChangedMeanwhile
            or WebServiceUpdateConflict { Reason: WebServiceUpdateConflictReason.ExpectedRevisionConflict }
            or AdvanceResourceDeploymentRevisionError or ResourceDeploymentMutationError
            {
                Value: ResourceDeploymentChanged or ResourceDeploymentComputeConfigurationChanged
                or ResourceDeploymentIngressConfigurationChanged,
            } => new GitOperationResult(operation.ResourceId, new DeclarationPreconditionsChanged()),
        WebServiceUpdateConflict => new GitOperationResult(operation.ResourceId, new GitDeclarationOwnershipConflict()),
        WebServiceDependencyUnavailable { Cause.Value: ConsumerSecretReferenceUnavailable secret } =>
            new GitOperationResult(operation.ResourceId, new WebServiceSecretReferenceRejected(secret)),
        WebServiceDependencyUnavailable dependency => new GitOperationResult(
            operation.ResourceId,
            new WebServiceDependencyRejected(dependency)),
        WebServiceNameAlreadyExists => Rejected(operation, WebServiceDeclarationError.ExplicitAdoptionRequired),
        WebServiceIsDeleting => Rejected(operation, WebServiceDeclarationError.ResourceDeleting),
        WebServiceUpdateUnavailable => Rejected(operation, WebServiceDeclarationError.PreparedResourceUnavailable),
        WebServiceReferenceUnavailable unavailable => Rejected(
            operation,
            unavailable.Reference switch
            {
                WebServiceReference.IsolationScope => WebServiceDeclarationError.ResourceGroupUnavailable,
                WebServiceReference.ComputeProfile => WebServiceDeclarationError.ComputeProfileUnavailable,
                _ => throw new ArgumentOutOfRangeException(nameof(error)),
            }),
        ResourceGroupOwnershipError => Rejected(operation, WebServiceDeclarationError.ResourceGroupUnavailable),
        ComputeProfileResolutionError => Rejected(operation, WebServiceDeclarationError.ComputeProfileUnavailable),
        DeploymentTargetNewWorkloadAdmissionError => Rejected(
            operation,
            WebServiceDeclarationError.DeploymentTargetUnavailable),
        DeploymentTargetPublicIngressAdmissionError or GeneratedDomainZoneError or GeneratedHostnameBindingError =>
            Rejected(operation, WebServiceDeclarationError.PublicIngressUnavailable),
        ResourceRegistrationMutationError => Rejected(
            operation,
            WebServiceDeclarationError.ResourceRegistrationUnavailable),
        CreateResourceDeploymentError or WebServiceHasNoActiveDeployments => Rejected(
            operation,
            WebServiceDeclarationError.PlacementUnavailable),
        WebServiceConnectionConflict { EndpointMissing: true } => Rejected(
            operation,
            WebServiceDeclarationError.ConnectedPortRemoved),
        ResourceDeploymentMutationError or WebServiceConnectionConflict => Rejected(
            operation,
            WebServiceDeclarationError.PlacementChanged),
        QuotaExecutionError => Rejected(operation, WebServiceDeclarationError.QuotaUnavailable),
        WebServiceKeptConnectionConflict => Rejected(operation, WebServiceDeclarationError.KeptConnectionConflict),
        // A change between an own and a built image replaces the service, and every connection of a manifest has a name.
        WebServiceImageMismatched or WebServiceConnectionNameRequired => Rejected(
            operation,
            WebServiceDeclarationError.UnexpectedOperation),
        // Only a removal has these answers.
        WebServiceConnectionsNotConfirmed or WebServiceHostnameAttachmentRemovalRequired
            or SourceBuildWebServiceHasActiveJobs => Rejected(
                operation,
                WebServiceDeclarationError.UnexpectedOperation),
    };

    private static GitOperationResult Rejected(GitOperation operation, WebServiceDeclarationError reason) => new(
        operation.ResourceId,
        new WebServiceDeclarationRejected(reason));
}
