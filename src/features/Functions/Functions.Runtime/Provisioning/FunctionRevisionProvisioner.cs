// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Logging;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Activation;
using Pole.Features.Functions.Runtime.Agent;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Functions.Protocol;

namespace Pole.Features.Functions.Runtime.Provisioning;

public sealed record FunctionRevisionProvisioningCompleted;

/// <summary>A temporary error stopped the attempt. Another attempt can succeed.</summary>
public sealed record FunctionRevisionProvisioningDeferred(
    string Code,
    string Reason
);

/// <summary>
///     A final error. The caller stores the failure and then stops the revision: only the stored failure proves that no
///     other handler started the revision meanwhile.
/// </summary>
/// <param name="Code">The failure code.</param>
/// <param name="Message">Why the revision failed.</param>
/// <param name="AfterReady">Whether the revision was already ready, so that only its promotion failed.</param>
public sealed record FunctionRevisionProvisioningFailed(
    string Code,
    string Message,
    bool AfterReady = false
);

public union FunctionRevisionProvisioningOutcome(
    FunctionRevisionProvisioningCompleted,
    FunctionRevisionProvisioningDeferred,
    FunctionRevisionProvisioningFailed);

public interface IFunctionRevisionProvisioner
{
    Task<FunctionRevisionProvisioningOutcome> ProvisionAsync(
        FunctionRevisionInKubernetes subject,
        CancellationToken cancellationToken);
}

public sealed class FunctionRevisionProvisioner(
    IFunctionRevisionActivator activator,
    IFunctionAgentClient agentClient,
    IFunctionRevisionKubernetesManager kubernetesManager,
    MarkFunctionRevisionReady markFunctionRevisionReady,
    PromoteFunctionRevision promoteFunctionRevision,
    ILogger<FunctionRevisionProvisioner> logger
) : IFunctionRevisionProvisioner
{
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(10);

    public async Task<FunctionRevisionProvisioningOutcome> ProvisionAsync(
        FunctionRevisionInKubernetes subject,
        CancellationToken cancellationToken)
    {
        var app = subject.App;
        var revision = subject.Revision;
        if (revision.Status is ReadyFunctionRevisionStatus)
            return await PromoteAsync(app, revision, cancellationToken);
        if (revision.Status is not ProvisioningFunctionRevisionStatus)
            return new FunctionRevisionProvisioningFailed(
                "revision-status",
                "Only a provisioning or ready Function revision can be provisioned.");

        var activation = await activator.EnsureActiveAsync(subject, cancellationToken);
        if (activation is FunctionRevisionActivationError activationFailure)
        {
            if (activationFailure.Value is FunctionActivationScaleRejected { Error: var error } && error.IsTemporary())
                return new FunctionRevisionProvisioningDeferred("activation", error.Message());
            return new FunctionRevisionProvisioningFailed("activation", activationFailure.Message());
        }

        var snapshot = (FunctionEndpointSnapshot)activation.Value;

        var metadataFailure = "No ready Function Agent returned valid metadata.";
        foreach (var endpoint in snapshot.Endpoints)
            try
            {
                using var metadataTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                metadataTimeout.CancelAfter(MetadataTimeout);
                var response = await agentClient.GetMetadataAsync(endpoint, app, revision, metadataTimeout.Token);
                if (!response.IsSuccess || response.Value is null)
                {
                    metadataFailure = response.Error?.Message ??
                        $"Function Agent metadata endpoint returned {(int)response.StatusCode}.";
                    continue;
                }

                metadataFailure = ValidateMetadata(response.Value, endpoint, app, revision) ?? "";
                if (metadataFailure.Length == 0)
                {
                    var scaled = await kubernetesManager.ScaleProvisioningAsync(
                        subject,
                        revision.Spec.Scaling.MinInstances,
                        cancellationToken);
                    if (scaled is FunctionRevisionKubernetesOperationError scaleFailure)
                    {
                        if (scaleFailure.IsTemporary())
                            return new FunctionRevisionProvisioningDeferred("minimum-scale", scaleFailure.Message());
                        return new FunctionRevisionProvisioningFailed("minimum-scale", scaleFailure.Message());
                    }

                    var ready = await markFunctionRevisionReady(app.TenantId, app.Id, revision.Id, cancellationToken);
                    if (ready is not FunctionRevisionLifecycleCompleted)
                        return new FunctionRevisionProvisioningFailed("readiness", ready.FailureMessage());

                    return await PromoteAsync(app, revision, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                metadataFailure = "Function Agent metadata request timed out.";
            }
            catch (Exception exception) when (exception is HttpRequestException or FunctionAgentProtocolException)
            {
                metadataFailure = exception.Message;
                logger.LogWarning(
                    exception,
                    "[function-agent-metadata-failed] Could not validate Agent endpoint {Address}:{Port} for revision {RevisionId}.",
                    endpoint.Address,
                    endpoint.Port,
                    revision.Id);
            }

        return new FunctionRevisionProvisioningFailed("agent-metadata", metadataFailure);
    }

    private async Task<FunctionRevisionProvisioningOutcome> PromoteAsync(
        FunctionApp app,
        FunctionRevision revision,
        CancellationToken cancellationToken)
    {
        var promoted = await promoteFunctionRevision(app.TenantId, app.Id, revision.Id, cancellationToken);
        return promoted is FunctionRevisionLifecycleCompleted
            ? new FunctionRevisionProvisioningCompleted()
            : new FunctionRevisionProvisioningFailed("promotion", promoted.FailureMessage(), AfterReady: true);
    }

    private static string? ValidateMetadata(
        FunctionAgentMetadataResponse metadata,
        FunctionEndpoint endpoint,
        FunctionApp app,
        FunctionRevision revision)
    {
        if (!string.Equals(metadata.ProtocolVersion, revision.Spec.RuntimeProtocolVersion, StringComparison.Ordinal))
            return "Function Agent protocol version does not match the revision.";
        if (!string.Equals(metadata.FunctionAppId, app.Id, StringComparison.Ordinal) || !string.Equals(
                metadata.RevisionId,
                revision.Id,
                StringComparison.Ordinal))
            return "Function Agent runtime identity does not match the revision.";
        if (!string.Equals(metadata.AgentInstanceId, endpoint.TargetUid, StringComparison.Ordinal))
            return "Function Agent instance identity does not match its Kubernetes Pod UID.";
        if (metadata.LifecycleState != FunctionAgentLifecycleState.Accepting)
            return "Function Agent is not accepting invocations.";

        var expected = revision.Spec.Handlers.ToDictionary(handler => handler.Name, StringComparer.Ordinal);
        if (metadata.Handlers.Count != expected.Count ||
            metadata.Handlers.Select(handler => handler.Name).Distinct(StringComparer.Ordinal).Count() !=
            expected.Count)
            return "Function Agent handler set does not match the revision.";
        foreach (var actual in metadata.Handlers)
            if (!expected.TryGetValue(actual.Name, out var handler) ||
                actual.TriggerKind != TriggerKind(handler.Trigger) ||
                actual.MaxConcurrencyPerInstance != handler.MaxConcurrencyPerInstance)
                return $"Function Agent handler '{actual.Name}' does not match the revision.";

        return null;
    }

    private static FunctionTriggerKind TriggerKind(FunctionTriggerSpec trigger) => trigger switch
    {
        HttpFunctionTriggerSpec => FunctionTriggerKind.Http,
        TimerFunctionTriggerSpec => FunctionTriggerKind.Timer,
        _ => throw new ArgumentOutOfRangeException(nameof(trigger), trigger, null),
    };
}
