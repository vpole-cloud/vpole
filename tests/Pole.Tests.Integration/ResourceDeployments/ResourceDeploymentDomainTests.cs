// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.Features.ResourceDeployments.Domain;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

public sealed class ResourceDeploymentDomainTests
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string ResourceId = "507f1f77bcf86cd799439012";
    private const string ResourceGroupId = "507f1f77bcf86cd799439013";
    private const string ScopeId = "507f1f77bcf86cd799439014";
    private const string RuntimeCellId = "507f1f77bcf86cd799439015";
    private const string TargetId = "507f1f77bcf86cd799439016";
    private const string DeploymentId = "507f1f77bcf86cd799439017";
    private const string ClaimId = "507f1f77bcf86cd799439018";

    private static readonly ResourceTypeId TestResourceType = ResourceTypeId.Create("pole/test-resource");

    private static readonly DateTime CreatedAtUtc = new(2026, 7, 29, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Factory_CreatesSingleTargetPlacementKey_AndWaitingState()
    {
        var deployment = CreateDeployment(runtimeCellReady: false);

        Assert.Equal($"{TestResourceType.Value}:{ResourceId}:single", deployment.PlacementKey);
        Assert.Equal(ResourcePlacementCapability.SingleTarget, deployment.PlacementCapability);
        Assert.Equal(1, deployment.Revision);
        Assert.Equal(1, deployment.ResourceRevision);
        Assert.Equal(1, deployment.FixedReplicas);
        Assert.Equal(0, deployment.ReferenceFence);
        Assert.Equal(1, deployment.DesiredGeneration);
        Assert.Equal(0, deployment.ObservedGeneration);
        Assert.IsType<WaitingForRuntimeCellResourceDeploymentState>(deployment.State);
        Assert.Empty(deployment.Endpoints);

        var document = deployment.ToBsonDocument();
        Assert.Equal(TestResourceType.Value, document["ResourceType"].AsString);
        Assert.Equal(0, document["PlacementCapability"].AsInt32);
    }

    [Fact]
    public void NewIntentDuringClaim_IsQueuedAfterCurrentOperationCompletes()
    {
        var claimed = CreateDeployment(runtimeCellReady: true)
            .Start(
                expectedGeneration: 1,
                ResourceDeploymentOperation.Apply,
                ClaimId,
                CreatedAtUtc.AddMinutes(1),
                CreatedAtUtc.AddMinutes(6));
        var changed = claimed.RequestReconciliation(
            claimed.ResolvedPlacement,
            runtimeCellReady: true,
            CreatedAtUtc.AddMinutes(2));

        Assert.Equal(2, changed.DesiredGeneration);
        Assert.IsType<ReconcilingResourceDeploymentState>(changed.State);

        var completed = changed.Complete(
            expectedGeneration: 1,
            ResourceDeploymentOperation.Apply,
            ClaimId,
            [ResourceDeploymentEndpoint.Create("Public", "app.example.test", 443, "https")],
            CreatedAtUtc.AddMinutes(3));

        var pending = Assert.IsType<PendingResourceDeploymentState>(completed.State);
        Assert.Equal(2, pending.Generation);
        Assert.Equal(ResourceDeploymentOperation.Apply, pending.Operation);
        Assert.Equal(1, completed.ObservedGeneration);
    }

    [Fact]
    public void DeleteDuringApplyClaim_IsSerializedBehindCurrentClaim()
    {
        var claimed = CreateDeployment(runtimeCellReady: true)
            .Start(
                expectedGeneration: 1,
                ResourceDeploymentOperation.Apply,
                ClaimId,
                CreatedAtUtc.AddMinutes(1),
                CreatedAtUtc.AddMinutes(6));

        var deleting = claimed.RequestDeletion(CreatedAtUtc.AddMinutes(2));
        var afterApply = deleting.Complete(
            expectedGeneration: 1,
            ResourceDeploymentOperation.Apply,
            ClaimId,
            [],
            CreatedAtUtc.AddMinutes(3));

        var pendingDelete = Assert.IsType<PendingResourceDeploymentState>(afterApply.State);
        Assert.Equal(ResourceDeploymentOperation.Delete, pendingDelete.Operation);
        Assert.Equal(2, pendingDelete.Generation);
    }

    [Fact]
    public void FailedCurrentOperation_CanBeRetriedWithoutChangingGeneration()
    {
        var claimed = CreateDeployment(runtimeCellReady: true)
            .Start(
                expectedGeneration: 1,
                ResourceDeploymentOperation.Apply,
                ClaimId,
                CreatedAtUtc.AddMinutes(1),
                CreatedAtUtc.AddMinutes(6));
        var failed = claimed.Fail(
            expectedGeneration: 1,
            ResourceDeploymentOperation.Apply,
            ClaimId,
            "KubernetesUnavailable",
            "Kubernetes API is temporarily unavailable.",
            retryable: true,
            CreatedAtUtc.AddMinutes(2),
            CreatedAtUtc.AddMinutes(3));

        var retried = failed.Retry(CreatedAtUtc.AddMinutes(3));

        var pending = Assert.IsType<PendingResourceDeploymentState>(retried.State);
        Assert.Equal(1, pending.Generation);
        Assert.Equal(ResourceDeploymentOperation.Apply, pending.Operation);
    }

    [Fact]
    public void FirstApply_ServesOnlyOnceItCompletes()
    {
        var pending = CreateDeployment(runtimeCellReady: true);
        var claimed = pending.Start(
            expectedGeneration: 1,
            ResourceDeploymentOperation.Apply,
            ClaimId,
            CreatedAtUtc.AddMinutes(1),
            CreatedAtUtc.AddMinutes(6));
        var failed = claimed.Fail(
            expectedGeneration: 1,
            ResourceDeploymentOperation.Apply,
            ClaimId,
            "KubernetesUnavailable",
            "Kubernetes API is temporarily unavailable.",
            retryable: true,
            CreatedAtUtc.AddMinutes(2),
            CreatedAtUtc.AddMinutes(3));

        Assert.False(pending.ServesAppliedGeneration);
        Assert.False(claimed.ServesAppliedGeneration);
        Assert.False(failed.ServesAppliedGeneration);
        Assert.False(failed.Retry(CreatedAtUtc.AddMinutes(3)).ServesAppliedGeneration);
        Assert.True(Applied().ServesAppliedGeneration);
    }

    // The periodic verification (RecoverResourceDeploymentOperation) must not withdraw what the deployment serves.
    [Fact]
    public void VerificationOfTheAppliedGeneration_KeepsServingUntilItFails()
    {
        var verifying = Applied().RequestVerification(CreatedAtUtc.AddMinutes(10));
        var claimed = verifying.Start(
            expectedGeneration: 1,
            ResourceDeploymentOperation.Apply,
            ClaimId,
            CreatedAtUtc.AddMinutes(11),
            CreatedAtUtc.AddMinutes(16));
        var verified = claimed.Complete(
            expectedGeneration: 1,
            ResourceDeploymentOperation.Apply,
            ClaimId,
            [],
            CreatedAtUtc.AddMinutes(12));
        var failed = claimed.Fail(
            expectedGeneration: 1,
            ResourceDeploymentOperation.Apply,
            ClaimId,
            "IngressBaselineUnavailable",
            "The runtime-cell ingress baseline could not be established.",
            retryable: true,
            CreatedAtUtc.AddMinutes(12),
            CreatedAtUtc.AddMinutes(13));

        Assert.IsType<PendingResourceDeploymentState>(verifying.State);
        Assert.True(verifying.ServesAppliedGeneration);
        Assert.IsType<ReconcilingResourceDeploymentState>(claimed.State);
        Assert.True(claimed.ServesAppliedGeneration);
        Assert.True(verified.ServesAppliedGeneration);
        Assert.False(failed.ServesAppliedGeneration);
        // The automatic retry verifies the same applied generation again, so it serves until it fails too.
        Assert.True(failed.Retry(CreatedAtUtc.AddMinutes(13)).ServesAppliedGeneration);
    }

    [Fact]
    public void NewGenerationOrDeletion_StopsServingTheAppliedGeneration()
    {
        var applied = Applied();

        Assert.False(
            applied.RequestReconciliation(applied.ResolvedPlacement, runtimeCellReady: true, CreatedAtUtc.AddMinutes(10))
                .ServesAppliedGeneration);
        Assert.False(applied.RequestDeletion(CreatedAtUtc.AddMinutes(10)).ServesAppliedGeneration);
    }

    [Fact]
    public void AppliedDeployment_RoundTripsStateAndGenericEndpoints()
    {
        var claimed = CreateDeployment(runtimeCellReady: true)
            .Start(
                expectedGeneration: 1,
                ResourceDeploymentOperation.Apply,
                ClaimId,
                CreatedAtUtc.AddMinutes(1),
                CreatedAtUtc.AddMinutes(6));
        var applied = claimed.Complete(
            expectedGeneration: 1,
            ResourceDeploymentOperation.Apply,
            ClaimId,
            [ResourceDeploymentEndpoint.Create("Public", "app.example.test", 443, "https")],
            CreatedAtUtc.AddMinutes(2));

        var roundTripped = BsonSerializer.Deserialize<ResourceDeployment>(applied.ToBson());

        Assert.IsType<AppliedResourceDeploymentState>(roundTripped.State);
        var endpoint = Assert.Single(roundTripped.Endpoints);
        Assert.Equal("Public", endpoint.Kind);
        Assert.Equal("app.example.test", endpoint.Host);

        var endpointDocument = applied.ToBsonDocument()["Endpoints"].AsBsonArray[0].AsBsonDocument;
        Assert.False(endpointDocument.Contains("_t"));
        Assert.Equal("Public", endpointDocument["Kind"].AsString);
        Assert.Equal("https", endpointDocument["Scheme"].AsString);
        Assert.Equal(TargetId, roundTripped.ResolvedPlacement.DeploymentTargetId);
        Assert.Equal(
            ResourceDeploymentTestData.ComputeProfileId,
            roundTripped.ResolvedPlacement.Compute.ComputeProfileId);
        Assert.Equal(250, roundTripped.ResolvedPlacement.Compute.Requests.CpuMillis);
    }

    [Fact]
    public void Factory_PersistsLogicalRevisionAndPerTargetFixedReplicas()
    {
        var placement = ResolvedResourcePlacement.Create(
            RuntimeCellId,
            TargetId,
            "pole-t-tenant-is-scope",
            runtimeCellGeneration: 1,
            targetWorkloadConfigurationRevision: 1,
            ResolvedIngressConfiguration.Create(
                "traefik",
                "letsencrypt-prod",
                "platform.example.test",
                ["store.platform.example.test"]),
            storage: null,
            ResourceDeploymentTestData.Compute(),
            CreatedAtUtc);

        var deployment = ResourceDeploymentFactory.Create(
            TenantId,
            TestResourceType,
            ResourceId,
            ResourceGroupId,
            ScopeId,
            placement,
            ResourcePlacementCapability.MultiTarget,
            runtimeCellReady: true,
            ResourceDeploymentFactory.DefaultOptions with
            {
                Id = DeploymentId,
                CreatedAtUtc = CreatedAtUtc,
                ResourceRevision = 4,
                FixedReplicas = 3,
            });

        Assert.Equal(4, deployment.ResourceRevision);
        Assert.Equal(3, deployment.FixedReplicas);
        Assert.Equal($"{TestResourceType.Value}:{ResourceId}:cell:{RuntimeCellId}", deployment.PlacementKey);
    }

    [Fact]
    public void ResolvedIngress_NormalizesAndOrdersHostnameSnapshot()
    {
        var ingress = ResolvedIngressConfiguration.Create(
            "traefik",
            "letsencrypt-prod",
            "Platform.Example.Test.",
            [
                "B.Platform.Example.Test",
                "a.platform.example.test",
                "b.platform.example.test",
            ]);

        Assert.Equal("platform.example.test", ingress.PublicBaseDomain);
        Assert.Equal(["a.platform.example.test", "b.platform.example.test"], ingress.Hostnames);
        Assert.Throws<ArgumentException>(() => ResolvedIngressConfiguration.Create(
            "traefik",
            "letsencrypt-prod",
            "platform.example.test",
            ["outside.example.test"]));
    }

    [Fact]
    public void RequestReconciliation_RejectsLogicalRevisionRegression()
    {
        var deployment = CreateDeployment(runtimeCellReady: true) with
        {
            ResourceRevision = 3,
        };

        Assert.Throws<InvalidOperationException>(() => deployment.RequestReconciliation(
            deployment.ResolvedPlacement,
            runtimeCellReady: true,
            CreatedAtUtc.AddMinutes(1),
            resourceRevision: 2));
    }

    [Fact]
    public void ConfigurePrepared_UpdatesAcceptedPlacementWithoutActivatingRuntime()
    {
        var prepared = CreateDeployment(runtimeCellReady: true, deferredActivation: true);
        var configured = prepared.ConfigurePrepared(
            prepared.ResolvedPlacement,
            CreatedAtUtc.AddMinutes(1),
            resourceRevision: 2,
            fixedReplicas: 3);

        Assert.IsType<PreparedResourceDeploymentState>(configured.State);
        Assert.Equal(2, configured.ResourceRevision);
        Assert.Equal(3, configured.FixedReplicas);
        Assert.Equal(prepared.Revision + 1, configured.Revision);
        Assert.Equal(prepared.DesiredGeneration + 1, configured.DesiredGeneration);
        Assert.Equal(0, configured.ObservedGeneration);
        Assert.Empty(configured.Endpoints);
        var restored = BsonSerializer.Deserialize<ResourceDeployment>(configured.ToBson());
        Assert.Equal(configured.ToBsonDocument(), restored.ToBsonDocument());
    }

    [Fact]
    public void ConfigurePrepared_DoesNotRevertAnActiveDeploymentToPrepared()
    {
        var active = CreateDeployment(runtimeCellReady: true);
        Assert.Throws<InvalidOperationException>(() => active.ConfigurePrepared(
            active.ResolvedPlacement,
            CreatedAtUtc.AddMinutes(1),
            resourceRevision: 2,
            fixedReplicas: 1));
    }

    private static ResourceDeployment Applied() => CreateDeployment(runtimeCellReady: true)
        .Start(
            expectedGeneration: 1,
            ResourceDeploymentOperation.Apply,
            ClaimId,
            CreatedAtUtc.AddMinutes(1),
            CreatedAtUtc.AddMinutes(6))
        .Complete(
            expectedGeneration: 1,
            ResourceDeploymentOperation.Apply,
            ClaimId,
            [],
            CreatedAtUtc.AddMinutes(2));

    private static ResourceDeployment CreateDeployment(bool runtimeCellReady, bool deferredActivation = false)
    {
        var placement = ResolvedResourcePlacement.Create(
            RuntimeCellId,
            TargetId,
            "pole-t-tenant-is-scope",
            runtimeCellGeneration: 1,
            targetWorkloadConfigurationRevision: 1,
            ResolvedIngressConfiguration.Create("traefik", "letsencrypt-prod"),
            storage: null,
            ResourceDeploymentTestData.Compute(),
            CreatedAtUtc);

        return ResourceDeploymentFactory.Create(
            TenantId,
            TestResourceType,
            ResourceId,
            ResourceGroupId,
            ScopeId,
            placement,
            ResourcePlacementCapability.SingleTarget,
            runtimeCellReady,
            ResourceDeploymentFactory.DefaultOptions with
            {
                Id = DeploymentId,
                CreatedAtUtc = CreatedAtUtc,
                DeferredActivation = deferredActivation,
            });
    }
}
