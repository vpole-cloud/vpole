// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Telemetry.Contracts;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;
using Xunit.Sdk;

namespace Pole.Tests.Integration.FunctionApps;

public sealed class FunctionResourceDeploymentAdapterTests
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string ResourceId = "507f1f77bcf86cd799439012";
    private const string GroupId = "507f1f77bcf86cd799439013";
    private const string ScopeId = "507f1f77bcf86cd799439014";
    private const string RuntimeCellId = "507f1f77bcf86cd799439015";
    private const string TargetId = "507f1f77bcf86cd799439016";
    private const string DeploymentId = "507f1f77bcf86cd799439017";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_WithoutLogicalApp_ClosesGatewayPolicyBeforeReturning(bool policyFailure)
    {
        var requests = new List<ResourceIngressPolicyRequest>();
        IResourceDeploymentAdapter subject = new FunctionResourceDeploymentAdapter(
            (
                _, _,
                _) => Task.FromResult<FunctionApp?>(null),
            (_, _) => throw new XunitException("No revisions should be loaded."),
            (_, _) => throw new XunitException("No revisions should be loaded."),
            null!,
            null!,
            (request, _) =>
            {
                requests.Add(request);
                return Task.FromResult<ReconcileResourceIngressPolicyOutcome>(
                    policyFailure ? new ResourceIngressPolicyUnavailable() : new ResourceIngressPolicyApplied());
            },
            (_, _) => throw new XunitException("Deletion needs no telemetry destinations."),
            NullLogger<FunctionResourceDeploymentAdapter>.Instance);

        var result = await subject.DeleteAsync(Context());

        var request = Assert.Single(requests);
        Assert.Equal("function-gateway", request.Purpose);
        Assert.Empty(request.AllowedTcpPorts);
        Assert.Equal(DeploymentId, request.ResourceDeploymentId);
        if (policyFailure)
        {
            var failed = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
            Assert.Equal("FunctionGatewayIngressCleanupUnavailable", failed.FailureCode);
            Assert.True(failed.Retryable);
        }
        else
        {
            Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(result);
        }
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(null, true, true)]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public async Task Egress_IsOpenWhenTheActiveOrThePendingRevisionNeedsIt(
        bool? active,
        bool? pending,
        bool expected)
    {
        var references = new FunctionAppRevisionReferences(
            active is { } activeAccess ? Revision("active", activeAccess) : null,
            pending is { } pendingAccess ? Revision("pending", pendingAccess) : null,
            // A failed revision stays the latest configuration, but runs no pods.
            Revision("failed", internetAccess: true));
        IResourceDeploymentAdapter subject = new FunctionResourceDeploymentAdapter(
            (
                _, _,
                _) => Task.FromResult<FunctionApp?>(App()),
            (_, _) => throw new XunitException("Resolving egress must not load every revision."),
            (_, _) => Task.FromResult(references),
            null!,
            null!,
            (_, _) => throw new XunitException("Resolving egress must not write ingress policies."),
            (_, _) => Task.FromResult<IReadOnlyList<EffectiveTelemetryDestination>>([]),
            NullLogger<FunctionResourceDeploymentAdapter>.Instance);

        Assert.Equal(
            ResourceEgressRules.None with { InternetAccess = expected },
            await subject.ResolveEgressAsync(Context()));
    }

    [Fact]
    public async Task Egress_OpensTheCollectorWithATelemetryDestination()
    {
        IResourceDeploymentAdapter subject = new FunctionResourceDeploymentAdapter(
            (
                _, _,
                _) => Task.FromResult<FunctionApp?>(App()),
            (_, _) => throw new XunitException("Resolving egress must not load every revision."),
            (_, _) => Task.FromResult(new FunctionAppRevisionReferences(null, null, null)),
            null!,
            null!,
            (_, _) => throw new XunitException("Resolving egress must not write ingress policies."),
            (request, _) => Task.FromResult<IReadOnlyList<EffectiveTelemetryDestination>>(
            [
                new EffectiveTelemetryDestination(
                    Assert.Single(request.Resources),
                    GroupId,
                    new TelemetryDelivered(
                        "destination",
                        new DeliveredTelemetrySignals(true, false, false),
                        TelemetryDeliverySource.ResourceGroup)),
            ]),
            NullLogger<FunctionResourceDeploymentAdapter>.Instance);

        Assert.Equal(["telemetry/collector"], (await subject.ResolveEgressAsync(Context())).OptionalDestinations);
    }

    private static FunctionApp App() => FunctionAppFactory.Create(
            TenantId,
            GroupId,
            new FunctionPlacementIdentity(DeploymentId, RuntimeCellId, TargetId),
            "orders",
            "orders",
            Spec(),
            [],
            DateTimeOffset.UnixEpoch)
        .FunctionApp;

    private static FunctionRevision Revision(string id, bool internetAccess) => FunctionRevision.CreateProvisioning(
        id,
        TenantId,
        ResourceId,
        1,
        Spec().ToRevisionSpec() with { InternetAccess = internetAccess },
        DateTimeOffset.UnixEpoch);

    private static FunctionRevisionSpecInput Spec() => new(
        new FunctionImage("example.test", "function", "v1", Digest: null, PullSecretName: null),
        "1",
        new FunctionConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretReference>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 1, 1, 1, 60, 30),
        [],
        InternetAccess: false);

    private static ResourceDeploymentReconciliationContext Context() => new(
        new ResourceDeploymentReconciliationSnapshot(
            DeploymentId,
            TenantId,
            FunctionResourceDeployment.ResourceType,
            ResourceId,
            GroupId,
            ScopeId,
            RuntimeCellId,
            ResourceRevision: 1,
            FixedReplicas: 1,
            DesiredGeneration: 2,
            UpdatedAtUtc: DateTime.UtcNow,
            new ResourceDeploymentResolvedPlacementSnapshot(
                TargetId,
                TargetWorkloadConfigurationRevision: 1,
                "pole-functions",
                Ingress: null,
                Storage: null,
                ResourceDeploymentTestData.ContractCompute(TargetId))));
}
