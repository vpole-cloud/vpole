// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Declarations;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Workloads;

namespace Pole.Features.Functions.Application.Commands;

internal sealed record PlacedFunctionApp(
    FunctionApp App,
    FunctionRevision? Revision,
    PlacementSummaryDto? Placement,
    ActorAuditEntry? AuditEntry = null
);

internal union FunctionStepOutcome(PlacedFunctionApp, FunctionCommandError);

internal sealed record FunctionPreparation(
    string TenantId,
    string FunctionAppId,
    string Name,
    string FunctionRoute,
    FunctionResources Resources,
    SelectedFunctionReferences Selected
);

/// <summary>The placement of an app at the version that a command read or has just created.</summary>
internal sealed record FunctionPlacementVersion(
    string DeploymentId,
    long Revision,
    string IsolationScopeId,
    string ComputeProfileId
);

/// <param name="Current">The app, read again in the transaction.</param>
/// <param name="PreviousSecrets">Secrets that the running and the newest revision use.</param>
/// <param name="RepeatsConfiguration">The specification and the tags are the stored ones, so Git finds no difference.</param>
internal sealed record FunctionConfigurationChange(
    FunctionApp Current,
    FunctionRevisionSpec Spec,
    ImmutableHashSet<string> Tags,
    FunctionQuotaAllocation AdmittedQuota,
    IReadOnlyList<ConsumerSecretKeyReference> PreviousSecrets,
    FunctionPlacementVersion Placement,
    ResourceDeploymentComputeConfiguration Compute,
    bool RepeatsConfiguration = false
);

/// <summary>The two steps of a new app. A later change repeats the second one.</summary>
internal sealed class FunctionProvisioning(
    PersistPreparedFunctionApp persistPrepared,
    PersistFunctionAppRevision persistRevision,
    IResourceRegistrar registrar,
    CreateResourceDeployment createPlacement,
    RequestResourceDeploymentSetApply applyPlacements,
    AdmitConsumerSecretReferences admitSecrets,
    IGitOwnership git,
    TimeProvider clock
)
{
    /// <summary>The app, its route and its inactive placement exist, so others may refer to it. Nothing runs yet.</summary>
    public async Task<FunctionStepOutcome> PrepareAsync(
        FunctionPreparation preparation,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var (tenantId, functionAppId, name, functionRoute, resources, selected) = preparation;
        if (await registrar.RegisterAsync(
                new RegisterResourceRequest(
                    tenantId,
                    selected.ResourceGroupId,
                    new ResourceRegistrationDescriptor(FunctionResourceDeployment.ResourceType, functionAppId, name)),
                session,
                cancellationToken) is ResourceRegistrationMutationError registrationError)
            return new FunctionCommandError(registrationError);

        // Nothing of a function reads the ingress settings of its placement: its public address is the gateway's.
        var created = await createPlacement(
            new CreateResourceDeploymentRequest(
                ObjectId.GenerateNewId().ToString(),
                tenantId,
                FunctionResourceDeployment.ResourceType,
                functionAppId,
                selected.ResourceGroupId,
                selected.IsolationScopeId,
                new ResolvedResourceDeploymentTarget(
                    selected.Target.Id,
                    selected.Target.WorkloadConfiguration.Revision,
                    null),
                selected.Compute.ToFunctionResourceDeploymentConfiguration(resources),
                Storage: null,
                ResourcePlacementCapability.SingleTarget,
                DeferredActivation: true),
            session,
            cancellationToken);
        if (created is CreateResourceDeploymentError placementError)
            return new FunctionCommandError(placementError);
        var placement = (PlacementSummaryDto)created.Value;

        var app = FunctionAppFactory.CreatePrepared(
            tenantId,
            selected.ResourceGroupId,
            new FunctionPlacementIdentity(
                placement.DeploymentId,
                placement.RuntimeCellId,
                placement.DeploymentTargetId),
            name,
            functionRoute,
            clock.GetUtcNow(),
            FunctionAppFactory.DefaultCreateOptions with { FunctionAppId = functionAppId });
        return await persistPrepared(app, session, cancellationToken) switch
        {
            FunctionAppPrepared => new PlacedFunctionApp(
                app,
                null,
                placement,
                FunctionAudit.Entry(
                    app,
                    FunctionAudit.Created,
                    FunctionAudit.PreparedChanges(selected.Compute.DisplayName))),
            FunctionAppNameTaken taken => new FunctionCommandError(taken),
            FunctionRouteTaken taken => new FunctionCommandError(taken),
        };
    }

    /// <summary>
    ///     The app runs these values already. The owner is checked still, so that an app of a repository gives a user one
    ///     answer for every change.
    /// </summary>
    public async Task<FunctionStepOutcome> KeepAsync(
        FunctionApp current,
        FunctionRevision revision,
        PlacementSummaryDto? placement,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => await git.AllowsApplyAsync(
        new GitOwnedResourceRequest(current.TenantId, FunctionDeclarations.Kind, current.Id),
        session,
        cancellationToken)
        ? new PlacedFunctionApp(current, revision, placement)
        : new FunctionCommandError(new FunctionAppGitOwnedConfiguration(current.Id));

    /// <summary>The app gets a new revision, and its placement is reconciled.</summary>
    public async Task<FunctionStepOutcome> ConfigureAsync(
        FunctionConfigurationChange change,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var current = change.Current;
        if (await admitSecrets(
                new AdmitConsumerSecretReferencesRequest(
                    current.TenantId,
                    current.ResourceGroupId,
                    change.Placement.IsolationScopeId,
                    FunctionResourceDeployment.ResourceType,
                    current.Id,
                    change.PreviousSecrets,
                    FunctionSecretReferences.From(change.Spec.Configuration),
                    ConsumerSecretAvailabilityPolicy.RequireAvailable,
                    PreviousSecretReferenceRetention.KeepUntilRolloutConfirmed),
                session,
                cancellationToken) is ConsumerSecretReferenceUnavailable unavailable)
            return new FunctionCommandError(new FunctionSecretReferenceRejected(unavailable.Reason));

        var now = clock.GetUtcNow();
        var persisted = await persistRevision(
            new PersistFunctionAppRevisionRequest(
                current,
                FunctionRevision.CreateProvisioning(
                    ObjectId.GenerateNewId().ToString(),
                    current.TenantId,
                    current.Id,
                    current.NextRevisionNumber,
                    change.Spec,
                    now),
                change.AdmittedQuota,
                change.Tags,
                now,
                change.RepeatsConfiguration),
            session,
            cancellationToken);
        if (persisted is FunctionAppRevisionChanged changed)
            return new FunctionCommandError(changed);
        if (persisted is FunctionAppGitOwnedConfiguration owned)
            return new FunctionCommandError(owned);
        var revision = (FunctionRevision)persisted.Value;

        return await applyPlacements(
                new ResourceDeploymentSetApplyRequest(
                    current.TenantId,
                    FunctionResourceDeployment.ResourceType,
                    current.Id,
                    revision.RevisionNumber,
                    [
                        new ResourceDeploymentSetApplyItem(
                            change.Placement.DeploymentId,
                            change.Placement.Revision,
                            new ComputeProfileReference(change.Placement.ComputeProfileId),
                            new PreserveIngress(),
                            change.Compute,
                            FixedReplicas: 1),
                    ]),
                session,
                cancellationToken) switch
            {
                MutatedResourceDeployments applied => new PlacedFunctionApp(
                    current,
                    revision,
                    applied.Placements.Single()),
                ResourceDeploymentMutationError placementError => new FunctionCommandError(placementError),
            };
    }
}
