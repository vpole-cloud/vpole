// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Audit.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Declarations;
using Pole.Features.WebServices.Application.Releases;
using Pole.Features.WebServices.Domain;
using Pole.Workloads;

namespace Pole.Features.WebServices.Application.Commands;

/// <summary>A written service and its placement. The audit entry is null when the step changed no recorded field.</summary>
internal sealed record PlacedWebService(
    WebService Service,
    PlacementSummaryDto? Placement,
    ActorAuditEntry? AuditEntry = null
);

internal union WebServiceStepOutcome(PlacedWebService, WebServiceCommandError);

/// <summary>A new service whose IDs are chosen and whose references are resolved.</summary>
internal sealed record WebServicePreparation(
    string TenantId,
    string WebServiceId,
    string Name,
    WebServiceSpec Spec,
    ImmutableHashSet<string> Tags,
    int Replicas,
    string ComputeProfile,
    SelectedWebServiceReferences Selected
);

/// <param name="Service">The service as it is stored: active with an image, prepared without one.</param>
/// <param name="Selected">Where the service runs.</param>
/// <param name="Replicas">The replicas of its placement.</param>
/// <param name="PublicTarget">The admitted ingress of a public service.</param>
internal sealed record NewWebService(
    WebService Service,
    SelectedWebServiceReferences Selected,
    int Replicas,
    DeploymentTargetPublicIngressDto? PublicTarget
);

/// <param name="Current">The service as the transaction read it.</param>
/// <param name="Next">The service with its new configuration.</param>
/// <param name="Placement">The placement that the command read before the transaction.</param>
/// <param name="Compute">The compute settings of the placement after the change.</param>
/// <param name="Replicas">The replicas of the placement after the change.</param>
/// <param name="PublicTarget">The admitted ingress, when the change opens the service.</param>
internal sealed record WebServiceConfigurationChange(
    WebService Current,
    WebService Next,
    ResourceDeploymentPlanningItem Placement,
    ResourceDeploymentComputeConfiguration Compute,
    int Replicas,
    DeploymentTargetPublicIngressDto? PublicTarget
)
{
    /// <summary>The service waits for its first build, so nothing may run yet.</summary>
    public bool AwaitsArtifact => Next.Spec.Image is PendingSourceBuildImage;

    /// <summary>Whether the pods or the network change. New tags alone leave a running service alone.</summary>
    public bool ReachesPlacement =>
        AwaitsArtifact || Placement.State == ResourceDeploymentPlanningState.Prepared ||
        Replicas != Placement.FixedReplicas || Compute.ComputeProfileId != Placement.Compute.ComputeProfileId ||
        Current.Exposure.Mode != Next.Exposure.Mode || !Current.Spec.HasSameConfiguration(Next.Spec);
}

/// <summary>The writes of the commands. The caller owns the transaction, the quota and the audit record.</summary>
internal sealed class WebServiceProvisioning(
    IActorContext actors,
    IResourceRegistrar registrar,
    CreateResourceDeployment createPlacement,
    RequestResourceDeploymentSetApply applyPlacements,
    AdvanceResourceDeploymentRevision advancePlacement,
    WebServicePublicAccess publicAccess,
    IGitOwnership git,
    PersistCreatedWebService persistCreated,
    PersistUpdatedWebServiceOutcome persistUpdated,
    PersistCurrentWebServiceRelease persistRelease,
    TimeProvider clock
)
{
    /// <summary>The service and its inactive placement exist, so others may refer to it. Nothing runs yet.</summary>
    public async Task<WebServiceStepOutcome> PrepareAsync(
        WebServicePreparation preparation,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var selected = preparation.Selected;
        var service = WebServiceFactory.Create(
                preparation.Name,
                preparation.TenantId,
                selected.ResourceGroupId,
                selected.IsolationScopeId,
                preparation.Spec,
                WebServiceExposure.Create(),
                WebServiceFactory.DefaultOptions with
                {
                    Id = preparation.WebServiceId,
                    Tags = preparation.Tags,
                    Lifecycle = new PreparedWebServiceLifecycle(),
                })
            .BindDeclaredPlacement(
                new WebServiceDeclaredPlacement(
                    selected.Target.TechnicalName,
                    selected.Target.Id,
                    preparation.ComputeProfile,
                    selected.Compute.ComputeProfileId));

        // The step that gives the service its configuration also gives a public one its ingress.
        var added = await AddAsync(
            service,
            ObjectId.GenerateNewId().ToString(),
            selected,
            preparation.Replicas,
            ingress: null,
            session,
            cancellationToken);
        if (added is WebServiceCommandError refused)
            return refused;
        if ((await persistCreated(session, service, service.ToCreateEvent(deployment: null), cancellationToken)).Value
            is WebServiceNameAlreadyExists taken)
            return new WebServiceCommandError(taken);

        return Created(service, (PlacementSummaryDto)added.Value, preparation.Replicas, selected);
    }

    /// <summary>
    ///     The service exists with its placement and public address. With an image it also has its first release; without
    ///     one it waits for its build configuration.
    /// </summary>
    public async Task<WebServiceStepOutcome> CreateAsync(
        NewWebService creation,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var (service, selected) = (creation.Service, creation.Selected);
        var deploymentId = ObjectId.GenerateNewId().ToString();
        ResourceDeploymentIngressConfiguration? ingress = null;
        if (creation.PublicTarget is { } publicTarget)
        {
            var opened = await publicAccess.OpenAsync(service, deploymentId, publicTarget, session, cancellationToken);
            if (opened is WebServiceCommandError notOpened)
                return notOpened;
            ingress = (ResourceDeploymentIngressConfiguration)opened.Value;
        }

        var added = await AddAsync(
            service,
            deploymentId,
            selected,
            creation.Replicas,
            ingress,
            session,
            cancellationToken);
        if (added is WebServiceCommandError refused)
            return refused;
        var placement = (PlacementSummaryDto)added.Value;

        var createdEvent = service.ToCreateEvent(WebServiceDeploymentWorkflow.ToEventDeployment(placement));
        if ((await persistCreated(session, service, createdEvent, cancellationToken)).Value is
            WebServiceNameAlreadyExists taken)
            return new WebServiceCommandError(taken);

        var created = Created(service, placement, creation.Replicas, selected);
        if (service.Lifecycle is ActiveWebServiceLifecycle)
            await persistRelease(
                session,
                Release(null, service, placement, createdEvent.EventCore, created.AuditEntry!.Changes),
                cancellationToken);
        return created;
    }

    private static PlacedWebService Created(
        WebService service,
        PlacementSummaryDto placement,
        int replicas,
        SelectedWebServiceReferences selected) => new(
        service,
        placement,
        WebServiceAudit.Entry(
            service,
            WebServiceAudit.Created,
            WebServiceAudit.CreationChanges(service, [(replicas, selected.Compute.DisplayName)])));

    /// <summary>Registers a new service in its group and creates its placement.</summary>
    private async Task<PlaceWebServiceOutcome> AddAsync(
        WebService service,
        string deploymentId,
        SelectedWebServiceReferences selected,
        int replicas,
        ResourceDeploymentIngressConfiguration? ingress,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (await registrar.RegisterAsync(
                new RegisterResourceRequest(
                    service.TenantId,
                    service.ResourceGroupId,
                    new ResourceRegistrationDescriptor(
                        WebServiceResourceDeployment.ResourceType,
                        service.Id,
                        service.Name)),
                session,
                cancellationToken) is ResourceRegistrationMutationError registrationError)
            return new WebServiceCommandError(registrationError);

        return await createPlacement(
                new CreateResourceDeploymentRequest(
                    deploymentId,
                    service.TenantId,
                    WebServiceResourceDeployment.ResourceType,
                    service.Id,
                    service.ResourceGroupId,
                    service.IsolationScopeId,
                    new ResolvedResourceDeploymentTarget(
                        selected.Target.Id,
                        selected.Target.WorkloadConfiguration.Revision,
                        ingress),
                    selected.Compute.ToResourceDeploymentConfiguration(),
                    Storage: null,
                    ResourcePlacementCapability.SingleTarget,
                    replicas,
                    service.ActiveRevision,
                    DeferredActivation: service.Lifecycle is PreparedWebServiceLifecycle),
                session,
                cancellationToken) switch
            {
                PlacementSummaryDto placement => placement,
                CreateResourceDeploymentError error => new WebServiceCommandError(error),
            };
    }

    /// <summary>
    ///     The service gets its new configuration with its placement, public address and release. A service that still
    ///     waits for its first build has no release until the build delivers an image.
    /// </summary>
    public async Task<WebServiceStepOutcome> ConfigureAsync(
        WebServiceConfigurationChange change,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var (current, next) = (change.Current, change.Next);
        var placed = await PlaceAsync(change, session, cancellationToken);
        if (placed is WebServiceCommandError refused)
            return refused;
        var placement = (PlacementSummaryDto)placed.Value;

        var updated = next.ToUpdatedEvent(WebServiceDeploymentWorkflow.ToEventDeployment(placement));
        switch (await persistUpdated(session, current, next, updated, cancellationToken))
        {
            case WebServiceUpdateConflict conflict:
                return new WebServiceCommandError(conflict);
            case WebServiceConnectionConflict conflict:
                return new WebServiceCommandError(conflict);
            case WebServiceDependencyUnavailable unavailable:
                return new WebServiceCommandError(unavailable);
            case WebServiceUpdateAccepted:
                break;
        }

        IReadOnlyList<AuditChange> changes =
        [
            .. WebServiceAudit.ConfigurationChanges(current, next),
            .. WebServiceAudit.PlacementChanges(
                [(change.Placement.FixedReplicas, change.Placement.Compute.DisplayName)],
                [WebServiceAudit.Placement(placement)]),
        ];
        if (!change.AwaitsArtifact)
            await persistRelease(
                session,
                Release(current, next, placement, updated.EventCore, changes),
                cancellationToken);

        // Git configures every service that it prepared, so that step alone is not worth a record. A user who starts a
        // prepared service did something, even with the same values.
        return new PlacedWebService(
            next,
            placement,
            changes.Count == 0 && actors.Current is AutomationActor
                ? null
                : WebServiceAudit.Entry(next, WebServiceAudit.Updated, changes));
    }

    /// <summary>
    ///     Nothing changes. The owner is checked still, so that a service of a repository gives a user one answer for every
    ///     change.
    /// </summary>
    public async Task<WebServiceStepOutcome> KeepAsync(
        WebService current,
        PlacementSummaryDto? placement,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => await git.AllowsApplyAsync(
        new GitOwnedResourceRequest(current.TenantId, WebServiceDeclarations.Kind, current.Id),
        session,
        cancellationToken)
        ? new PlacedWebService(current, placement)
        : new WebServiceCommandError(
            new WebServiceUpdateConflict(current.Id, WebServiceUpdateConflictReason.GitOwnedConfiguration));

    private async Task<PlaceWebServiceOutcome> PlaceAsync(
        WebServiceConfigurationChange change,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var (next, placement) = (change.Next, change.Placement);
        if (!change.ReachesPlacement)
            return await advancePlacement(
                    new ResourceDeploymentResourceRevisionRequest(
                        next.TenantId,
                        WebServiceResourceDeployment.ResourceType,
                        next.Id,
                        next.ActiveRevision),
                    session,
                    cancellationToken) switch
                {
                    MutatedResourceDeployments advanced => advanced.Placements.Single(
                        WebServiceDeploymentWorkflow.IsDesiredPlacement),
                    AdvanceResourceDeploymentRevisionError error => new WebServiceCommandError(error),
                };

        var ingress = await publicAccess.ChangeAsync(next, placement, change.PublicTarget, session, cancellationToken);
        if (ingress is WebServiceCommandError refused)
            return refused;

        return await applyPlacements(
                new ResourceDeploymentSetApplyRequest(
                    next.TenantId,
                    WebServiceResourceDeployment.ResourceType,
                    next.Id,
                    next.ActiveRevision,
                    [
                        new ResourceDeploymentSetApplyItem(
                            placement.DeploymentId,
                            placement.Revision,
                            new ComputeProfileReference(placement.Compute.ComputeProfileId),
                            (ResourceDeploymentIngressChange)ingress.Value,
                            change.Compute,
                            change.Replicas),
                    ],
                    change.AwaitsArtifact
                        ? ResourceDeploymentActivation.KeepPrepared
                        : ResourceDeploymentActivation.Reconcile),
                session,
                cancellationToken) switch
            {
                MutatedResourceDeployments applied => applied.Placements.Single(),
                ResourceDeploymentMutationError error => new WebServiceCommandError(error),
            };
    }

    private WebServiceRelease Release(
        WebService? current,
        WebService next,
        PlacementSummaryDto placement,
        EventCore eventCore,
        IReadOnlyList<AuditChange> changes)
    {
        var (userId, email, provenance) = actors.Current switch
        {
            UserActor user => (user.UserId, user.Email, (WebServiceReleaseProvenance?)null),
            GitOperationActor { Operation.Context: var context } => (null, null,
                new GitOpsReleaseProvenance(
                    context.SourceId,
                    context.RunId,
                    context.Authority.Commit,
                    current?.Spec.Image.ResolvedImage?.Tag,
                    next.Spec.Image.ResolvedImage!.Tag)),
            var other => throw new InvalidOperationException($"{other.GetType().Name} cannot release a web service."),
        };
        return WebServiceReleaseFactory.CreatePending(
            next.TenantId,
            next.Id,
            next.ActiveRevision,
            current is null or { Lifecycle: PreparedWebServiceLifecycle }
                ? WebServiceReleaseAction.Create
                : WebServiceReleaseAction.Update,
            userId,
            email,
            next.Spec,
            WebServiceDeploymentWorkflow.ToReleaseDeployment(placement),
            eventCore.TraceId,
            eventCore.CorrelationId,
            new WebServiceReleaseFactory.CreateOptions(
                ObjectId.GenerateNewId().ToString(),
                clock.GetUtcNow().UtcDateTime),
            next.Exposure,
            provenance,
            WebServiceAudit.ReleaseChanges(changes));
    }

    private union PlaceWebServiceOutcome(PlacementSummaryDto, WebServiceCommandError);
}
