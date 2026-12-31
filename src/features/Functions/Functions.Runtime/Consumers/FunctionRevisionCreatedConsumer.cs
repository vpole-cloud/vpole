// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Microsoft.Extensions.Logging;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Runtime.Provisioning;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Events;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Provisioning;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Events;

namespace Pole.Features.Functions.Runtime.Consumers;

public sealed class FunctionRevisionCreatedConsumer(
    LoadFunctionRevisionProvisioningSubject loadProvisioningSubject,
    LoadFunctionAppById loadFunctionAppById,
    LoadExactResourceDeploymentRuntimePlacement loadDeploymentPlacement,
    IFunctionResourcePlacementResolver placementResolver,
    IFunctionRevisionKubernetesManager kubernetesManager,
    FailFunctionRevision failFunctionRevision,
    RecordFunctionRevisionStartFailure recordStartFailure,
    IEnumerable<IFunctionRevisionProvisioner> provisioners,
    ILogger<FunctionRevisionCreatedConsumer> logger
) : IConsumer<FunctionRevisionCreatedEvent>, IConsumer<ResourceDeploymentAppliedEvent>,
    IConsumer<ResourceDeploymentFailedEvent>
{
    public Task Consume(ConsumeContext<FunctionRevisionCreatedEvent> context) => HandleAsync(
        context.Message,
        context.CancellationToken,
        FunctionRevisionCreatedConsumerDefinition.RetriesAgain(context));

    public Task Consume(ConsumeContext<ResourceDeploymentAppliedEvent> context) => HandleAppliedAsync(
        context.Message,
        context.CancellationToken,
        FunctionRevisionCreatedConsumerDefinition.RetriesAgain(context));

    public Task Consume(ConsumeContext<ResourceDeploymentFailedEvent> context) =>
        HandleFailedAsync(context.Message, context.CancellationToken);

    /// <param name="message">The created revision.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <param name="retriesAgain">
    ///     Whether a temporary error throws <see cref="FunctionRevisionStartInterruptedException" />, because the caller
    ///     then handles the same message again, instead of storing a failed check.
    /// </param>
    public async Task HandleAsync(
        FunctionRevisionCreatedEvent message,
        CancellationToken cancellationToken = default,
        bool retriesAgain = false) => await HandleRevisionAsync(
        message.EventCore.TenantId,
        message.FunctionAppId,
        message.RevisionId,
        message.Placement,
        retriesAgain,
        cancellationToken);

    public async Task HandleAppliedAsync(
        ResourceDeploymentAppliedEvent message,
        CancellationToken cancellationToken = default,
        bool retriesAgain = false)
    {
        var pending = await LoadPendingAsync(
            new DeploymentIdentity(
                message.EventCore.TenantId,
                message.ResourceType,
                message.ResourceId,
                message.ResourceDeploymentId,
                message.RuntimeCellId,
                message.Generation),
            cancellationToken);
        // A verification of this generation may have begun since the event. It does not stop a revision from starting.
        if (pending is null || !pending.Deployment.ServesAppliedGeneration)
            return;

        await HandleRevisionAsync(
            pending.App.TenantId,
            pending.App.Id,
            pending.RevisionId,
            expectedPlacement: null,
            retriesAgain,
            cancellationToken);
    }

    /// <summary>
    ///     A deployment that cannot be retried never sends the applied event that a deferred revision waits for. Without
    ///     a failed revision the Function App would also reject every further update.
    /// </summary>
    public async Task HandleFailedAsync(
        ResourceDeploymentFailedEvent message,
        CancellationToken cancellationToken = default)
    {
        if (message.Retryable || !string.Equals(
                message.Operation,
                nameof(ResourceDeploymentDesiredOperation.Apply),
                StringComparison.Ordinal))
            return;

        var pending = await LoadPendingAsync(
            new DeploymentIdentity(
                message.EventCore.TenantId,
                message.ResourceType,
                message.ResourceId,
                message.ResourceDeploymentId,
                message.RuntimeCellId,
                message.Generation),
            cancellationToken);
        if (pending is null || pending.Deployment.Status != ResourceDeploymentStatus.Failed)
            return;

        await FailAsync(
            pending.App.TenantId,
            pending.App.Id,
            pending.RevisionId,
            new FunctionRevisionFailure(
                "resource-deployment",
                $"The resource deployment failed and cannot be retried ({message.FailureCode}).",
                Reason: null),
            onlyProvisioning: false,
            cancellationToken);
    }

    /// <summary>The revision that waits for exactly this deployment generation, if there is one.</summary>
    private async Task<PendingRevision?> LoadPendingAsync(
        DeploymentIdentity identity,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(
                identity.ResourceType,
                FunctionResourceDeployment.ResourceType.Value,
                StringComparison.Ordinal))
            return null;

        var app = await loadFunctionAppById(identity.TenantId, identity.ResourceId, cancellationToken);
        if (app is null || app.DesiredState != FunctionAppDesiredState.Enabled ||
            app.PendingRevisionId is not { } pendingRevisionId ||
            !string.Equals(app.Placement.ResourceDeploymentId, identity.DeploymentId, StringComparison.Ordinal) ||
            !string.Equals(app.Placement.RuntimeCellId, identity.RuntimeCellId, StringComparison.Ordinal))
            return null;

        var deployment = await loadDeploymentPlacement(
            new LoadExactResourceDeploymentRuntimePlacementRequest(
                TenantId: identity.TenantId,
                ResourceType: FunctionResourceDeployment.ResourceType,
                ResourceId: app.Id,
                DeploymentId: identity.DeploymentId),
            cancellationToken: cancellationToken);
        if (deployment is null || deployment.DesiredOperation != ResourceDeploymentDesiredOperation.Apply ||
            deployment.DesiredGeneration != identity.Generation ||
            !string.Equals(deployment.RuntimeCellId, identity.RuntimeCellId, StringComparison.Ordinal) ||
            !string.Equals(deployment.DeploymentTargetId, app.Placement.DeploymentTargetId, StringComparison.Ordinal))
            return null;

        return new PendingRevision(app, pendingRevisionId, deployment);
    }

    private async Task HandleRevisionAsync(
        string tenantId,
        string functionAppId,
        string revisionId,
        FunctionPlacementSnapshot? expectedPlacement,
        bool retriesAgain,
        CancellationToken cancellationToken)
    {
        var subject = await loadProvisioningSubject(tenantId, functionAppId, revisionId, cancellationToken);
        if (subject is null)
            throw new InvalidOperationException("Function App or revision no longer exists.");
        var app = subject.App;
        var revision = subject.Revision;
        if (revision.Status is not (ProvisioningFunctionRevisionStatus or ReadyFunctionRevisionStatus) ||
            app.DesiredState != FunctionAppDesiredState.Enabled || !string.Equals(
                app.PendingRevisionId,
                revision.Id,
                StringComparison.Ordinal))
            return;

        if (expectedPlacement is not null && !Matches(expectedPlacement, app.Placement))
            throw new InvalidOperationException("Function revision event placement does not match the Function App.");
        var placementResult = await placementResolver.ResolveForStartAsync(app, cancellationToken);
        if (placementResult is FunctionResourcePlacementNotReady)
        {
            // The revision and its deployment generation are saved together, so the applied event of that generation
            // starts the revision, whichever event arrives first.
            logger.LogInformation(
                "[function-revision-deferred] Revision {RevisionId}, app {FunctionAppId}: the resource deployment is not applied yet",
                revision.Id,
                app.Id);
            return;
        }

        if (placementResult is not FunctionResourcePlacement placement)
        {
            await FailAsync(
                tenantId,
                app.Id,
                revision.Id,
                new FunctionRevisionFailure(
                    "placement-mismatch",
                    "The resource deployment does not match the placement of the Function App.",
                    Reason: null),
                onlyProvisioning: false,
                cancellationToken);
            return;
        }

        var kubernetesRevision = new FunctionRevisionInKubernetes(app, revision, placement);

        if (revision.Status is ProvisioningFunctionRevisionStatus)
        {
            var applied = await kubernetesManager.ApplyAsync(kubernetesRevision, cancellationToken);
            if (applied is FunctionRevisionKubernetesOperationError applyFailure)
            {
                if (applyFailure.IsTemporary())
                {
                    await DeferAsync(
                        kubernetesRevision,
                        new FunctionRevisionFailure("kubernetes-apply", applyFailure.Message(), Reason: null),
                        retriesAgain,
                        cancellationToken);
                    return;
                }

                logger.LogError(
                    "[function-revision-provisioning-failed] Kubernetes could not apply revision {RevisionId} for Function App {FunctionAppId}: {Reason}",
                    revision.Id,
                    app.Id,
                    applyFailure.Message());
                await FailAndStopAsync(
                    kubernetesRevision,
                    new FunctionRevisionFailure("kubernetes-apply", applyFailure.Message(), Reason: null),
                    afterReady: false,
                    cancellationToken);
                return;
            }
        }

        var provisioner = provisioners.SingleOrDefault();
        if (provisioner is null)
        {
            await FailAndStopAsync(
                kubernetesRevision,
                new FunctionRevisionFailure(
                    "runtime-auth-unconfigured",
                    "Function runtime authentication is not configured.",
                    Reason: null),
                afterReady: revision.Status is ReadyFunctionRevisionStatus,
                cancellationToken);
            return;
        }

        var outcome = await provisioner.ProvisionAsync(kubernetesRevision, cancellationToken);
        await (outcome switch
        {
            FunctionRevisionProvisioningCompleted => Task.CompletedTask,
            FunctionRevisionProvisioningDeferred deferred => DeferAsync(
                kubernetesRevision,
                new FunctionRevisionFailure(deferred.Code, deferred.Reason, Reason: null),
                retriesAgain,
                cancellationToken),
            FunctionRevisionProvisioningFailed failed => FailAndStopAsync(
                kubernetesRevision,
                new FunctionRevisionFailure(failed.Code, failed.Message, failed.Reason),
                failed.AfterReady,
                cancellationToken),
        });
    }

    /// <summary>
    ///     Counts a check that a temporary error stopped. The deployment stays applied, so its periodic verification
    ///     sends another applied event, which starts the next check. The last check fails the revision.
    /// </summary>
    private async Task DeferAsync(
        FunctionRevisionInKubernetes subject,
        FunctionRevisionFailure failure,
        bool retriesAgain,
        CancellationToken cancellationToken)
    {
        if (retriesAgain)
            throw new FunctionRevisionStartInterruptedException(failure);

        var revision = subject.Revision;
        var outcome = await recordStartFailure(revision, failure, cancellationToken);
        switch (outcome)
        {
            case FunctionRevisionStartDeferred:
                logger.LogWarning(
                    "[function-revision-deferred] Revision {RevisionId}, app {FunctionAppId}, {FailureCode}: {Reason}",
                    revision.Id,
                    subject.App.Id,
                    failure.Code,
                    failure.Message);
                return;
            case FunctionRevisionStartAbandoned abandoned:
                logger.LogError(
                    "[function-revision-provisioning-failed] Revision {RevisionId}, app {FunctionAppId}, {FailureCode}: {Reason}",
                    revision.Id,
                    subject.App.Id,
                    failure.Code,
                    abandoned.Failure.Message);
                // Only now: the stored failure proves that no other handler started the revision meanwhile.
                await StopAsync(subject, cancellationToken);
                return;
            case FunctionRevisionStartSuperseded:
                logger.LogInformation(
                    "[function-revision-already-settled] Revision {RevisionId}, app {FunctionAppId}: ignored failure {FailureCode}",
                    revision.Id,
                    subject.App.Id,
                    failure.Code);
                await StopIfFailedAsync(subject, cancellationToken);
                return;
            case QuotaExecutionError:
                throw new InvalidOperationException("Function revision quota update failed.");
            default:
                throw new InvalidOperationException("Unsupported Function revision start outcome.");
        }
    }

    /// <summary>
    ///     Stores a final error and then stops the revision. The order matters: until the failure is stored, another
    ///     handler can make the same revision ready or active, and then this error is outdated.
    /// </summary>
    private async Task FailAndStopAsync(
        FunctionRevisionInKubernetes subject,
        FunctionRevisionFailure failure,
        bool afterReady,
        CancellationToken cancellationToken)
    {
        var stored = await FailAsync(
            subject.App.TenantId,
            subject.App.Id,
            subject.Revision.Id,
            failure,
            onlyProvisioning: !afterReady,
            cancellationToken);
        if (stored)
            await StopAsync(subject, cancellationToken);
        else
            await StopIfFailedAsync(subject, cancellationToken);
    }

    /// <summary>
    ///     Another handler settled the revision. If it failed the revision, this one may have scaled it up again after
    ///     that. The failed status is final, so the revision cannot be started between the read and the scale.
    /// </summary>
    private async Task StopIfFailedAsync(FunctionRevisionInKubernetes subject, CancellationToken cancellationToken)
    {
        var current = await loadProvisioningSubject(
            subject.App.TenantId,
            subject.App.Id,
            subject.Revision.Id,
            cancellationToken);
        if (current?.Revision.Status is FailedFunctionRevisionStatus)
            await StopAsync(subject, cancellationToken);
    }

    /// <summary>
    ///     Scales a failed revision to zero. An error is only logged, because the failure is already stored:
    ///     <see cref="FunctionFinishedRevisionCleanup" /> deletes the objects of failed revisions later.
    /// </summary>
    private async Task StopAsync(FunctionRevisionInKubernetes subject, CancellationToken cancellationToken)
    {
        try
        {
            var stopped = await kubernetesManager.ScaleProvisioningAsync(subject, 0, cancellationToken);
            if (stopped is FunctionRevisionKubernetesOperationError stopFailure)
                logger.LogWarning(
                    "[function-revision-stop-failed] Could not return failed revision {RevisionId} to zero replicas: {Reason}",
                    subject.Revision.Id,
                    stopFailure.Message());
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                exception,
                "[function-revision-stop-failed] Could not return failed revision {RevisionId} to zero replicas",
                subject.Revision.Id);
        }
    }

    private static bool Matches(FunctionPlacementSnapshot snapshot, FunctionPlacementIdentity placement) =>
        string.Equals(snapshot.ResourceDeploymentId, placement.ResourceDeploymentId, StringComparison.Ordinal) &&
        string.Equals(snapshot.RuntimeCellId, placement.RuntimeCellId, StringComparison.Ordinal) && string.Equals(
            snapshot.DeploymentTargetId,
            placement.DeploymentTargetId,
            StringComparison.Ordinal);

    /// <returns>Whether the stored revision has this failure. Otherwise the failure is outdated and was ignored.</returns>
    private async Task<bool> FailAsync(
        string tenantId,
        string functionAppId,
        string revisionId,
        FunctionRevisionFailure failure,
        bool onlyProvisioning,
        CancellationToken cancellationToken)
    {
        var failed = await failFunctionRevision(
            tenantId,
            functionAppId,
            revisionId,
            failure,
            onlyProvisioning,
            cancellationToken);
        if (failed is FunctionRevisionLifecycleCompleted)
            return true;
        if (failed.Value is not (FunctionRevisionNotPending or FunctionRevisionNotProvisioning
            or FunctionAppIsNotEnabled or FunctionAppNotFound or FunctionRevisionNotFound))
            throw new InvalidOperationException(failed.FailureMessage());

        // Another handler finished this revision or made it ready, or the app is being deleted.
        logger.LogInformation(
            "[function-revision-already-settled] Revision {RevisionId}, app {FunctionAppId}: ignored failure {FailureCode}",
            revisionId,
            functionAppId,
            failure.Code);
        return false;
    }

    private sealed record DeploymentIdentity(
        string TenantId,
        string ResourceType,
        string ResourceId,
        string DeploymentId,
        string RuntimeCellId,
        long Generation
    );

    private sealed record PendingRevision(
        FunctionApp App,
        string RevisionId,
        ResourceDeploymentRuntimePlacementDto Deployment
    );
}

public static class FunctionRuntimeFeature;
