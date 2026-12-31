// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Activation;
using Pole.Features.Functions.Runtime.Agent;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Provisioning;
using Pole.Functions.Protocol;
using Xunit;

namespace Pole.Features.Functions.Tests;

public sealed class FunctionRevisionProvisionerTests
{
    [Fact]
    public async Task Valid_agent_metadata_makes_the_revision_ready_and_promotes_it()
    {
        var subject = CreateSubject();
        var endpoint = new FunctionEndpoint("10.0.0.1", 8080, "pod-1");
        var lifecycle = new RecordingLifecycle();
        var provisioner = new FunctionRevisionProvisioner(
            new ReadyActivator(endpoint, subject),
            new MetadataClient(Metadata(subject, "pod-1")),
            lifecycle.MarkReadyAsync,
            lifecycle.PromoteAsync,
            NullLogger<FunctionRevisionProvisioner>.Instance);

        var outcome = await provisioner.ProvisionAsync(subject, CancellationToken.None);

        Assert.IsType<FunctionRevisionProvisioningCompleted>(outcome.Value);
        Assert.Equal(subject.Revision.Id, lifecycle.MarkedReadyRevisionId);
        Assert.Equal(subject.Revision.Id, lifecycle.PromotedRevisionId);
    }

    [Fact]
    public async Task Ready_revision_resumes_at_promotion_without_repeating_bootstrap_work()
    {
        var provisioning = CreateSubject();
        var subject = provisioning with
        {
            Revision = provisioning.Revision.MarkReady(DateTimeOffset.UtcNow),
        };
        var endpoint = new FunctionEndpoint("10.0.0.1", 8080, "pod-1");
        var lifecycle = new RecordingLifecycle();
        var provisioner = new FunctionRevisionProvisioner(
            new ReadyActivator(endpoint, subject),
            new MetadataClient(Metadata(subject, "pod-1")),
            lifecycle.MarkReadyAsync,
            lifecycle.PromoteAsync,
            NullLogger<FunctionRevisionProvisioner>.Instance);

        var outcome = await provisioner.ProvisionAsync(subject, CancellationToken.None);

        Assert.IsType<FunctionRevisionProvisioningCompleted>(outcome.Value);
        Assert.Null(lifecycle.MarkedReadyRevisionId);
        Assert.Equal(subject.Revision.Id, lifecycle.PromotedRevisionId);
    }

    [Fact]
    public async Task Typed_promotion_failure_is_reported_to_the_provisioning_workflow()
    {
        var provisioning = CreateSubject();
        var subject = provisioning with
        {
            Revision = provisioning.Revision.MarkReady(DateTimeOffset.UtcNow),
        };
        var endpoint = new FunctionEndpoint("10.0.0.1", 8080, "pod-1");
        var lifecycle = new RecordingLifecycle
        {
            PromoteOutcome = new FunctionRevisionNotReady(subject.Revision.Id),
        };
        var provisioner = new FunctionRevisionProvisioner(
            new ReadyActivator(endpoint, subject),
            new MetadataClient(Metadata(subject, "pod-1")),
            lifecycle.MarkReadyAsync,
            lifecycle.PromoteAsync,
            NullLogger<FunctionRevisionProvisioner>.Instance);

        var outcome = await provisioner.ProvisionAsync(subject, CancellationToken.None);

        var failed = Assert.IsType<FunctionRevisionProvisioningFailed>(outcome.Value);
        Assert.Equal("promotion", failed.Code);
        Assert.Equal("Function revision is not ready for promotion.", failed.Message);
        Assert.True(failed.AfterReady);
    }

    [Fact]
    public async Task Metadata_identity_mismatch_fails_without_promotion()
    {
        var subject = CreateSubject();
        var endpoint = new FunctionEndpoint("10.0.0.1", 8080, "pod-1");
        var lifecycle = new RecordingLifecycle();
        var provisioner = new FunctionRevisionProvisioner(
            new ReadyActivator(endpoint, subject),
            new MetadataClient(Metadata(subject, "another-pod")),
            lifecycle.MarkReadyAsync,
            lifecycle.PromoteAsync,
            NullLogger<FunctionRevisionProvisioner>.Instance);

        var outcome = await provisioner.ProvisionAsync(subject, CancellationToken.None);

        var failed = Assert.IsType<FunctionRevisionProvisioningFailed>(outcome.Value);
        Assert.Equal("agent-metadata", failed.Code);
        Assert.False(failed.AfterReady);
        Assert.Null(lifecycle.PromotedRevisionId);
    }

    [Fact]
    public async Task Gateway_source_restoration_resumes_activation_without_failing_revision()
    {
        var subject = CreateSubject();
        var endpoint = new FunctionEndpoint("10.0.0.1", 8080, "pod-1");
        var activator = new RecoveringGatewayActivator(endpoint, subject);
        var lifecycle = new RecordingLifecycle();
        var provisioner = new FunctionRevisionProvisioner(
            activator,
            new MetadataClient(Metadata(subject, "pod-1")),
            lifecycle.MarkReadyAsync,
            lifecycle.PromoteAsync,
            NullLogger<FunctionRevisionProvisioner>.Instance);

        var deferred = await provisioner.ProvisionAsync(subject, CancellationToken.None);
        Assert.IsType<FunctionRevisionProvisioningDeferred>(deferred.Value);
        Assert.Null(lifecycle.MarkedReadyRevisionId);

        activator.GatewaySourceAvailable = true;
        var recovered = await provisioner.ProvisionAsync(subject, CancellationToken.None);

        Assert.IsType<FunctionRevisionProvisioningCompleted>(recovered.Value);
        Assert.Equal(subject.Revision.Id, lifecycle.MarkedReadyRevisionId);
        Assert.Equal(subject.Revision.Id, lifecycle.PromotedRevisionId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_temporary_scale_error_defers_the_revision(bool temporary)
    {
        var subject = CreateSubject();
        FunctionRevisionKubernetesOperationError error = temporary
            ? new FunctionRevisionKubernetesUnavailable("Kubernetes answered HTTP 503.")
            : new FunctionRevisionKubernetesOperationRejected("Kubernetes rejected the request with HTTP 403.");
        var lifecycle = new RecordingLifecycle();
        var provisioner = new FunctionRevisionProvisioner(
            new FailingActivator(new FunctionActivationScaleRejected(error)),
            new MetadataClient(Metadata(subject, "pod-1")),
            lifecycle.MarkReadyAsync,
            lifecycle.PromoteAsync,
            NullLogger<FunctionRevisionProvisioner>.Instance);

        var outcome = await provisioner.ProvisionAsync(subject, CancellationToken.None);

        if (temporary)
            Assert.Equal(new FunctionRevisionProvisioningDeferred("activation", error.Message()), outcome.Value);
        else
            Assert.Equal(new FunctionRevisionProvisioningFailed("activation", error.Message()), outcome.Value);
        Assert.Null(lifecycle.MarkedReadyRevisionId);
    }

    [Fact]
    public async Task Reason_of_a_start_that_took_too_long_is_kept()
    {
        var subject = CreateSubject();
        var lifecycle = new RecordingLifecycle();
        var provisioner = new FunctionRevisionProvisioner(
            new FailingActivator(new FunctionActivationTimedOut("Too late.", "ErrImagePull")),
            new MetadataClient(Metadata(subject, "pod-1")),
            lifecycle.MarkReadyAsync,
            lifecycle.PromoteAsync,
            NullLogger<FunctionRevisionProvisioner>.Instance);

        var outcome = await provisioner.ProvisionAsync(subject, CancellationToken.None);

        Assert.Equal(
            new FunctionRevisionProvisioningFailed("activation", "Too late.", Reason: "ErrImagePull"),
            outcome.Value);
    }

    private static FunctionAgentMetadataResponse Metadata(FunctionRevisionInKubernetes subject, string instanceId) =>
        new(
            PoleFunctionProtocol.Version,
            "test-runtime",
            instanceId,
            subject.App.Id,
            subject.Revision.Id,
            FunctionAgentLifecycleState.Accepting,
            [new FunctionHandlerMetadata("webhook", FunctionTriggerKind.Http, 4)]);

    private static FunctionRevisionInKubernetes CreateSubject()
    {
        var spec = new FunctionRevisionSpecInput(
            new FunctionImage("registry.example", "team/functions", "v1", null, null),
            PoleFunctionProtocol.Version,
            new FunctionConfiguration(
                ImmutableDictionary<string, string>.Empty,
                ImmutableDictionary<string, FunctionSecretReference>.Empty),
            new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
            new FunctionScalingPolicy(0, 5, 4, 8, 30, 30),
            [
                new FunctionHandlerSpec(
                    "webhook",
                    4,
                    new HttpFunctionTriggerSpec("", "orders", ["POST"], FunctionExposure.Public)),
            ],
            InternetAccess: false);
        var created = FunctionAppFactory.Create(
            "tenant-1",
            "group-1",
            new FunctionPlacementIdentity(
                "507f1f77bcf86cd799439091",
                "507f1f77bcf86cd799439092",
                "507f1f77bcf86cd799439093"),
            "orders",
            "orders",
            spec,
            [],
            DateTimeOffset.UtcNow);
        var app = created.FunctionApp with { Id = "507f1f77bcf86cd799439011" };
        var revision = created.Revision with
        {
            Id = "507f1f77bcf86cd799439012",
            FunctionAppId = app.Id,
        };
        return new FunctionRevisionInKubernetes(
            app,
            revision,
            new FunctionResourcePlacement(
                app.Placement.ResourceDeploymentId,
                app.Placement.RuntimeCellId,
                app.Placement.DeploymentTargetId,
                "functions",
                "507f1f77bcf86cd799439044",
                DeploymentPlacements.Compute));
    }

    private sealed class ReadyActivator(
        FunctionEndpoint endpoint,
        FunctionRevisionInKubernetes subject
    ) : IFunctionRevisionActivator
    {
        public Task<FunctionRevisionActivationOutcome> EnsureActiveAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default,
            bool forceScaleFence = false) => Task.FromResult<FunctionRevisionActivationOutcome>(
            new FunctionEndpointSnapshot(
                new FunctionServiceKey(subject.Placement.DeploymentTargetId, subject.Namespace, subject.ServiceName),
                [endpoint],
                DateTimeOffset.UtcNow));
    }

    private sealed class FailingActivator(
        FunctionRevisionActivationError error
    ) : IFunctionRevisionActivator
    {
        public Task<FunctionRevisionActivationOutcome> EnsureActiveAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default,
            bool forceScaleFence = false) => Task.FromResult<FunctionRevisionActivationOutcome>(error);
    }

    private sealed class RecoveringGatewayActivator(
        FunctionEndpoint endpoint,
        FunctionRevisionInKubernetes subject
    ) : IFunctionRevisionActivator
    {
        public bool GatewaySourceAvailable { get; set; }

        public Task<FunctionRevisionActivationOutcome> EnsureActiveAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default,
            bool forceScaleFence = false) => Task.FromResult<FunctionRevisionActivationOutcome>(
            GatewaySourceAvailable
                ? new FunctionEndpointSnapshot(
                    new FunctionServiceKey(
                        subject.Placement.DeploymentTargetId,
                        subject.Namespace,
                        subject.ServiceName),
                    [endpoint],
                    DateTimeOffset.UtcNow)
                : new FunctionRevisionActivationError(
                    new FunctionActivationScaleRejected(
                        new FunctionRevisionGatewaySourceUnavailable(
                            "The Function gateway source is not configured."))));
    }

    private sealed class MetadataClient(
        FunctionAgentMetadataResponse metadata
    ) : IFunctionAgentClient
    {
        public Task<FunctionAgentProtocolResponse<FunctionAgentMetadataResponse>> GetMetadataAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            CancellationToken cancellationToken) => Task.FromResult(
            new FunctionAgentProtocolResponse<FunctionAgentMetadataResponse>(HttpStatusCode.OK, metadata, null));

        public Task<FunctionAgentProtocolResponse<FunctionAgentStatusResponse>> GetStatusAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>> ReserveAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            ReserveFunctionAttemptRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FunctionAgentProtocolResponse<StartFunctionAttemptResponse>> ExecuteAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            string attemptId,
            ExecuteFunctionAttemptRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>> ObserveAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            string attemptId,
            int waitUpToMilliseconds,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RecordingLifecycle
    {
        public string? MarkedReadyRevisionId { get; private set; }
        public string? PromotedRevisionId { get; private set; }

        public FunctionRevisionLifecycleOutcome PromoteOutcome { get; init; }
            = new FunctionRevisionLifecycleCompleted();

        public Task<FunctionRevisionLifecycleOutcome> MarkReadyAsync(
            string tenantId,
            string functionAppId,
            string revisionId,
            CancellationToken cancellationToken = default)
        {
            MarkedReadyRevisionId = revisionId;
            return Task.FromResult<FunctionRevisionLifecycleOutcome>(new FunctionRevisionLifecycleCompleted());
        }

        public Task<FunctionRevisionLifecycleOutcome> PromoteAsync(
            string tenantId,
            string functionAppId,
            string revisionId,
            CancellationToken cancellationToken = default)
        {
            PromotedRevisionId = revisionId;
            return Task.FromResult(PromoteOutcome);
        }
    }
}
