// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Endpoints.Deployments;
using Pole.Features.WebServices.Application.Endpoints.Releases;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

[Collection(IntegrationTestCollection.Global3)]
public sealed class WebServicePlacementQuotaTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_AfterRemovingTarget_ReleasesOnlyRemainingDesiredUsage(bool cleanupCompleted)
    {
        var secondTargetId = ObjectId.GenerateNewId().ToString();
        Services.GetRequiredService<TestDeploymentTargetLookup>()
            .AddEligibleTarget(secondTargetId, "apps.second.test.local");
        await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .ReplaceOneAsync(
                profile => profile.Id == TestData.DefaultComputeProfileId,
                TestData.SeedComputeProfile(deploymentTargetIds: [TestData.DefaultDeploymentTargetId, secondTargetId]));
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var request = Data.CreateWebServiceRequest(group.Id);
        var created = (await Mediator.Send(
            request with
            {
                Body = request.Body with
                {
                    Placement = new WebServicePlacementRequest(
                        null,
                        [
                            new WebServiceDeploymentTargetRequest(TestData.DefaultDeploymentTargetId, 2),
                            new WebServiceDeploymentTargetRequest(secondTargetId, 3),
                        ]),
                },
            })).AssertSuccess();
        (await Mediator.Send(Data.CreateWebServiceRequest(group.Id, "unrelated"))).AssertSuccess();
        await AssertUsageAsync(1750, 1792, 7, 2);

        var removed = created.Deployments.Single(deployment => deployment.DeploymentTargetId == secondTargetId);
        (await Mediator.Send(
                new DeleteWebServiceDeploymentRequest(created.WebServiceId, removed.DeploymentId, Data.TenantId, Data.User)))
            .AssertSuccess();
        await AssertUsageAsync(1000, 1024, 4, 2);
        if (cleanupCompleted)
        {
            var deleting = await DbContext.ResourceDeployments
                .Find(item => item.Id == removed.DeploymentId)
                .SingleAsync();
            var claimId = ObjectId.GenerateNewId().ToString();
            var started = deleting.UpdatedAtUtc.AddSeconds(1);
            var deleted = deleting
                .Start(
                    deleting.DesiredGeneration,
                    ResourceDeploymentOperation.Delete,
                    claimId,
                    started,
                    started.AddMinutes(1))
                .Complete(
                    deleting.DesiredGeneration,
                    ResourceDeploymentOperation.Delete,
                    claimId,
                    [],
                    started.AddSeconds(1));
            await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deleted.Id, deleted);
        }

        (await Mediator.Send(new DeleteWebServiceRequest(created.WebServiceId, Data.TenantId, Data.User))).AssertSuccess();
        await AssertUsageAsync(500, 512, 2, 1);

        (await Mediator.Send(new DeleteWebServiceRequest(created.WebServiceId, Data.TenantId, Data.User))).AssertSuccess();
        await AssertUsageAsync(500, 512, 2, 1);
    }

    [Fact]
    public async Task SharedScaling_AfterRemovingTarget_ChargesOnlyDesiredDeployments()
    {
        var created = await CreateMultiTargetAsync();
        var removed = created.Deployments.Single(deployment => deployment.FixedReplicas == 3);
        (await Mediator.Send(
                new DeleteWebServiceDeploymentRequest(created.WebServiceId, removed.DeploymentId, Data.TenantId, Data.User)))
            .AssertSuccess();
        var scaling = TestData.ValidWebServiceSpec() with
        {
            Autoscaling = new AutoscalingSpecDto(1, 4, new AutoscalingMetricDto("cpu", 80)),
        };

        var updated = (await Mediator.Send(
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(scaling, [], WebServiceExposureMode.Public),
                Data.TenantId,
                Data.User))).AssertSuccess();

        Assert.Single(updated.Deployments);
        Assert.DoesNotContain(updated.Deployments, item => item.DeploymentId == removed.DeploymentId);
        await AssertUsageAsync(1000, 1024, 4, 1);
        var retained = await DbContext.ResourceDeployments.Find(item => item.Id == removed.DeploymentId).SingleAsync();
        Assert.Equal(ResourceDeploymentOperation.Delete, retained.DesiredOperation);
        var release = await Fixture.Database
            .WebServiceReleases()
            .Find(item => item.WebServiceId == created.WebServiceId &&
                item.ResourceRevision == updated.ResourceRevision)
            .SingleAsync();
        Assert.Single(release.Deployments);
    }

    [Fact]
    public async Task TargetMutations_ChargeResolvedProfilesAndReplicas_OncePerLogicalResource()
    {
        var created = await CreateMultiTargetAsync();
        await AssertUsageAsync(1250, 1280, 5, 1);
        var changed = created.Deployments.Single(deployment => deployment.FixedReplicas == 3);
        var profileId = ObjectId.GenerateNewId().ToString();
        await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .InsertOneAsync(
                TestData.SeedComputeProfile(
                    id: profileId,
                    requestedCpuMillis: 500,
                    requestedMemoryMi: 768,
                    isDefault: false,
                    deploymentTargetIds: [changed.DeploymentTargetId]));

        (await Mediator.Send(
            new UpdateWebServiceDeploymentRequest(
                created.WebServiceId,
                changed.DeploymentId,
                new UpdateWebServiceDeploymentBody(4, profileId),
                Data.TenantId,
                Data.User))).AssertSuccess();
        await AssertUsageAsync(2500, 3584, 6, 1);

        var scaling = TestData.ValidWebServiceSpec() with
        {
            Autoscaling = new AutoscalingSpecDto(1, 5, new AutoscalingMetricDto("cpu", 80)),
        };
        (await Mediator.Send(
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(scaling, [], WebServiceExposureMode.Public),
                Data.TenantId,
                Data.User))).AssertSuccess();
        await AssertUsageAsync(3750, 5120, 10, 1);

        (await Mediator.Send(
                new DeleteWebServiceDeploymentRequest(created.WebServiceId, changed.DeploymentId, Data.TenantId, Data.User)))
            .AssertSuccess();
        await AssertUsageAsync(1250, 1280, 5, 1);
        (await Mediator.Send(
                new DeleteWebServiceDeploymentRequest(created.WebServiceId, changed.DeploymentId, Data.TenantId, Data.User)))
            .AssertFailure();
        await AssertUsageAsync(1250, 1280, 5, 1);

        var thirdTargetId = ObjectId.GenerateNewId().ToString();
        Services.GetRequiredService<TestDeploymentTargetLookup>()
            .AddEligibleTarget(thirdTargetId, "apps.third.test.local");
        var thirdProfileId = ObjectId.GenerateNewId().ToString();
        await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .InsertOneAsync(
                TestData.SeedComputeProfile(
                    id: thirdProfileId,
                    requestedCpuMillis: 750,
                    requestedMemoryMi: 1024,
                    isDefault: false,
                    deploymentTargetIds: [thirdTargetId]));
        (await Mediator.Send(
            new AddWebServiceDeploymentRequest(
                created.WebServiceId,
                new WebServiceDeploymentTargetRequest(thirdTargetId, 2, thirdProfileId),
                Data.TenantId,
                Data.User))).AssertSuccess();
        await AssertUsageAsync(5000, 6400, 10, 1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task StaleUpdate_AfterConcurrentRemoval_RollsBackQuotaAndCancelsReservation(int replicas)
    {
        var created = await CreateMultiTargetAsync();
        var remaining = created.Deployments.Single(deployment => deployment.FixedReplicas == 2);
        var removed = created.Deployments.Single(deployment => deployment.FixedReplicas == 3);
        var load = Services.GetRequiredService<LoadResourceDeploymentSet>();
        var reads = 0;
        LoadResourceDeploymentSet interleavedLoad = async (request, token) =>
        {
            var stale = await load(
                new LoadResourceDeploymentSetRequest(
                    TenantId: request.TenantId,
                    ResourceType: request.ResourceType,
                    ResourceId: request.ResourceId),
                cancellationToken: token);
            // The handler retries, so every attempt has to see a change after its read.
            if (++reads == 1)
                (await Mediator.Send(
                        new DeleteWebServiceDeploymentRequest(created.WebServiceId, removed.DeploymentId, Data.TenantId, Data.User)))
                    .AssertSuccess();
            else
                await AdvanceRevisionsAsync(created.WebServiceId, token);
            return stale;
        };
        var handler = ActivatorUtilities.CreateInstance<UpdateWebServiceDeploymentHandler>(Services, interleavedLoad);

        var result = await handler.HandleAsync(
            new UpdateWebServiceDeploymentRequest(
                created.WebServiceId,
                remaining.DeploymentId,
                new UpdateWebServiceDeploymentBody(replicas),
                Data.TenantId,
                Data.User));

        Assert.IsType<UpdateWebServiceDeploymentError>(result.Value);
        Assert.Equal(3, reads);
        await AssertUsageAsync(500, 512, 2, 1);
        var actual = await DbContext.ResourceDeployments.Find(item => item.Id == remaining.DeploymentId).SingleAsync();
        Assert.Equal(2, actual.FixedReplicas);
        if (replicas > remaining.FixedReplicas)
            Assert.Equal(
                reads,
                await Fixture.Database
                    .GetCollection<QuotaReservation>("QuotaReservations")
                    .CountDocumentsAsync(item => item.TenantId == Data.TenantId &&
                        item.State.Kind == QuotaReservationStateKinds.Cancelled));
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<QuotaReservation>("QuotaReservations")
                .CountDocumentsAsync(item => item.TenantId == Data.TenantId &&
                    item.State.Kind == QuotaReservationStateKinds.Active));
    }

    [Fact]
    public async Task Update_AfterConcurrentRemoval_ChargesOnlyTheRemainingPlacement()
    {
        var created = await CreateMultiTargetAsync();
        var remaining = created.Deployments.Single(deployment => deployment.FixedReplicas == 2);
        var removed = created.Deployments.Single(deployment => deployment.FixedReplicas == 3);
        var load = Services.GetRequiredService<LoadResourceDeploymentSet>();
        var reads = 0;
        LoadResourceDeploymentSet removeAfterFirstRead = async (request, token) =>
        {
            var snapshot = await load(request, token);
            if (++reads == 1)
                (await Mediator.Send(
                        new DeleteWebServiceDeploymentRequest(created.WebServiceId, removed.DeploymentId, Data.TenantId, Data.User)))
                    .AssertSuccess();
            return snapshot;
        };
        var handler
            = ActivatorUtilities.CreateInstance<UpdateWebServiceDeploymentHandler>(Services, removeAfterFirstRead);

        var result = await handler.HandleAsync(
            new UpdateWebServiceDeploymentRequest(
                created.WebServiceId,
                remaining.DeploymentId,
                new UpdateWebServiceDeploymentBody(4),
                Data.TenantId,
                Data.User));

        Assert.Equal(4, Assert.IsType<PlacementSummaryDto>(result.Value).FixedReplicas);
        Assert.Equal(2, reads);
        await AssertUsageAsync(1000, 1024, 4, 1);
        var retained = await DbContext.ResourceDeployments.Find(item => item.Id == removed.DeploymentId).SingleAsync();
        Assert.Equal(ResourceDeploymentOperation.Delete, retained.DesiredOperation);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(int.MaxValue, 3)]
    public async Task Removal_RetriesARevisionAdvancedAfterItsRead(int advances, int expectedReads)
    {
        var created = await CreateMultiTargetAsync();
        var removed = created.Deployments.Single(deployment => deployment.FixedReplicas == 3);
        var load = Services.GetRequiredService<LoadResourceDeploymentSet>();
        var reads = 0;
        LoadResourceDeploymentSet advanceAfterRead = async (request, token) =>
        {
            var snapshot = await load(request, token);
            if (++reads <= advances)
                await AdvanceRevisionsAsync(created.WebServiceId, token);
            return snapshot;
        };
        var handler = ActivatorUtilities.CreateInstance<DeleteWebServiceDeploymentHandler>(Services, advanceAfterRead);

        var result = await handler.HandleAsync(
            new DeleteWebServiceDeploymentRequest(created.WebServiceId, removed.DeploymentId, Data.TenantId, Data.User));

        Assert.Equal(expectedReads, reads);
        var stored = await DbContext.ResourceDeployments.Find(item => item.Id == removed.DeploymentId).SingleAsync();
        var releases = await Fixture.Database
            .WebServiceReleases()
            .CountDocumentsAsync(item => item.WebServiceId == created.WebServiceId);
        if (advances == 1)
        {
            Assert.IsType<PlacementSummaryDto>(result.Value);
            Assert.Equal(ResourceDeploymentOperation.Delete, stored.DesiredOperation);
            Assert.Equal(2, releases);
            await AssertUsageAsync(500, 512, 2, 1);
            return;
        }

        var error = Assert.IsType<DeleteWebServiceDeploymentError>(result.Value);
        Assert.IsType<ResourceDeploymentChanged>(Assert.IsType<ResourceDeploymentMutationError>(error.Value).Value);
        Assert.Equal(ResourceDeploymentOperation.Apply, stored.DesiredOperation);
        Assert.Equal(1, releases);
        await AssertUsageAsync(1250, 1280, 5, 1);
    }

    [Theory]
    [InlineData("redeploy")]
    [InlineData("rollback")]
    [InlineData("image-tag")]
    public async Task Release_AfterRemovingTarget_AppliesOnlyDesiredPlacements(string action)
    {
        var created = await CreateMultiTargetAsync();
        await Fixture.Database
            .WebServiceReleases()
            .UpdateOneAsync(
                item => item.WebServiceId == created.WebServiceId && item.ResourceRevision == 1,
                Builders<WebServiceRelease>.Update
                    .Set(item => item.Outcome, WebServiceReleaseOutcome.Succeeded)
                    .Set(item => item.CompletedAtUtc, DateTime.UtcNow));
        var removed = created.Deployments.Single(item => item.FixedReplicas == 3);
        (await Mediator.Send(
                new DeleteWebServiceDeploymentRequest(created.WebServiceId, removed.DeploymentId, Data.TenantId, Data.User)))
            .AssertSuccess();

        IReadOnlyList<PlacementSummaryDto> deployments;
        switch (action)
        {
            case "redeploy":
                var redeployed = (await Mediator.Send(
                        new RedeployWebServiceRequest(created.WebServiceId, Data.TenantId, ExpectedRevision: 2, User: Data.User)))
                    .AssertSuccess();
                deployments = Assert.IsType<RedeployWebServiceResponse>(redeployed.Value).Deployments;
                break;
            case "rollback":
                deployments = (await Mediator.Send(
                        new RollbackWebServiceRequest(
                            created.WebServiceId,
                            new RollbackWebServiceRequestBody(1, 2),
                            Data.TenantId,
                            Data.User))).AssertSuccess()
                    .Deployments;
                break;
            default:
                var context = new TenantContextAccessor
                {
                    Current = new TenantContext(Data.TenantId, "Test", TenantRole.Member, ResourceGroupRoles.None),
                };
                var handler = ActivatorUtilities.CreateInstance<UpdateWebServiceImageTagHandler>(
                    Services,
                    context,
                    new ResourceGroupAuthorizer(
                        new TenantPermissionEvaluator(
                            context,
                            Services.GetRequiredService<TenantPermissionCatalog>(),
                            new MembershipResourceGroupAccessResolver()),
                        Services.GetRequiredService<TenantPermissionCatalog>(),
                        Services.GetRequiredService<ResourceGroupLocators>(),
                        new AuthorizedNames(),
                        Services));
                var updated = await handler.HandleAsync(
                    new UpdateWebServiceImageTagRequest(
                        created.WebServiceId,
                        new UpdateWebServiceImageTagRequestBody("1.28", "manual"),
                        Data.TenantId,
                        ActorUserId: new ClaimValue<string?>(Data.UserId)));
                deployments = Assert.IsType<UpdateWebServiceImageTagResponse>(updated.Value).Deployments;
                break;
        }

        Assert.Single(deployments);
        Assert.DoesNotContain(deployments, item => item.DeploymentId == removed.DeploymentId);
        await AssertUsageAsync(500, 512, 2, 1);
        var retained = await DbContext.ResourceDeployments.Find(item => item.Id == removed.DeploymentId).SingleAsync();
        Assert.Equal(ResourceDeploymentOperation.Delete, retained.DesiredOperation);
        var release = await Fixture.Database
            .WebServiceReleases()
            .Find(item => item.WebServiceId == created.WebServiceId && item.ResourceRevision == 3)
            .SingleAsync();
        Assert.Single(release.Deployments);
    }

    [Fact]
    public async Task ConcurrentTargetScaling_CannotOvercommitOrLeaveActiveReservations()
    {
        var created = await CreateMultiTargetAsync();
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    Data.TenantId,
                    QuotaDelta.From(CpuQuota.QuotaKey, 1750),
                    DateTime.UtcNow));
        var load = Services.GetRequiredService<LoadResourceDeploymentSet>();
        var bothSnapshotsLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCount = 0;
        LoadResourceDeploymentSet synchronizedLoad = async (request, token) =>
        {
            var snapshot = await load(
                new LoadResourceDeploymentSetRequest(
                    TenantId: request.TenantId,
                    ResourceType: request.ResourceType,
                    ResourceId: request.ResourceId),
                cancellationToken: token);
            if (Interlocked.Increment(ref readCount) == 2)
                bothSnapshotsLoaded.SetResult();
            await bothSnapshotsLoaded.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            return snapshot;
        };
        using var firstScope = Services.CreateScope();
        using var secondScope = Services.CreateScope();
        // The handlers run without the Mediator pipeline, which would establish the caller's active tenant.
        foreach (var scope in new[] { firstScope, secondScope })
            scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>().Current =
                new TenantContext(Data.TenantId, "Test", TenantRole.Member, ResourceGroupRoles.None);
        var first = ActivatorUtilities.CreateInstance<UpdateWebServiceDeploymentHandler>(
            firstScope.ServiceProvider,
            synchronizedLoad);
        var second = ActivatorUtilities.CreateInstance<UpdateWebServiceDeploymentHandler>(
            secondScope.ServiceProvider,
            synchronizedLoad);

        var results = await Task.WhenAll(
            first.HandleAsync(
                new UpdateWebServiceDeploymentRequest(
                    created.WebServiceId,
                    created.Deployments[0].DeploymentId,
                    new UpdateWebServiceDeploymentBody(created.Deployments[0].FixedReplicas + 2),
                    Data.TenantId,
                    Data.User)),
            second.HandleAsync(
                new UpdateWebServiceDeploymentRequest(
                    created.WebServiceId,
                    created.Deployments[1].DeploymentId,
                    new UpdateWebServiceDeploymentBody(created.Deployments[1].FixedReplicas + 2),
                    Data.TenantId,
                    Data.User)));

        Assert.Single(results, result => result.Value is PlacementSummaryDto);
        Assert.Single(results, result => result.Value is UpdateWebServiceDeploymentError);
        await AssertUsageAsync(1750, 1792, 7, 1);
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<QuotaReservation>("QuotaReservations")
                .CountDocumentsAsync(item => item.TenantId == Data.TenantId &&
                    item.State.Kind == QuotaReservationStateKinds.Active));
        var persisted = await DbContext.ResourceDeployments
            .Find(item => item.ResourceId == created.WebServiceId)
            .ToListAsync();
        Assert.Equal(7, persisted.Sum(item => item.FixedReplicas));
    }

    [Fact]
    public async Task SharedScaling_StillChargesFailedDesiredPlacement()
    {
        var created = await CreateMultiTargetAsync();
        var original = await DbContext.ResourceDeployments
            .Find(item => item.Id == created.Deployments[0].DeploymentId)
            .SingleAsync();
        var claimId = ObjectId.GenerateNewId().ToString();
        var started = original.UpdatedAtUtc.AddMilliseconds(1);
        var failed = original.MarkRuntimeCellReady(started)
            .Start(
                original.DesiredGeneration,
                ResourceDeploymentOperation.Apply,
                claimId,
                started,
                started.AddMinutes(1))
            .Fail(
                original.DesiredGeneration,
                ResourceDeploymentOperation.Apply,
                claimId,
                "TargetUnavailable",
                "Test target failure",
                false,
                started.AddMilliseconds(1),
                started.AddSeconds(1));
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == failed.Id, failed);
        var scaling = TestData.ValidWebServiceSpec() with
        {
            Autoscaling = new AutoscalingSpecDto(1, 4, new AutoscalingMetricDto("cpu", 80)),
        };

        var updated = (await Mediator.Send(
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(scaling, [], WebServiceExposureMode.Public),
                Data.TenantId,
                Data.User))).AssertSuccess();

        Assert.Equal(2, updated.Deployments.Count);
        await AssertUsageAsync(2000, 2048, 8, 1);
    }

    private async Task<CreateWebServiceResponse> CreateMultiTargetAsync()
    {
        var secondTargetId = ObjectId.GenerateNewId().ToString();
        Services.GetRequiredService<TestDeploymentTargetLookup>()
            .AddEligibleTarget(secondTargetId, "apps.second.test.local");
        await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .ReplaceOneAsync(
                profile => profile.Id == TestData.DefaultComputeProfileId,
                TestData.SeedComputeProfile(deploymentTargetIds: [TestData.DefaultDeploymentTargetId, secondTargetId]));
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var request = Data.CreateWebServiceRequest(group.Id);
        return (await Mediator.Send(
            request with
            {
                Body = request.Body with
                {
                    Placement = new WebServicePlacementRequest(
                        null,
                        [
                            new WebServiceDeploymentTargetRequest(TestData.DefaultDeploymentTargetId, 2),
                            new WebServiceDeploymentTargetRequest(secondTargetId, 3),
                        ]),
                },
            })).AssertSuccess();
    }

    private Task AdvanceRevisionsAsync(string serviceId, CancellationToken ct) =>
        DbContext.ResourceDeployments.UpdateManyAsync(
            item => item.TenantId == Data.TenantId && item.ResourceId == serviceId,
            Builders<ResourceDeployment>.Update.Inc(item => item.Revision, 1),
            cancellationToken: ct);

    private async Task AssertUsageAsync(
        long cpu,
        long memory,
        long instances,
        long services)
    {
        var usage = await Fixture.Database
            .GetCollection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(item => item.TenantId == Data.TenantId)
            .SingleAsync();
        var values = usage.Values.ToDictionary(item => item.Key, item => item.Value);
        Assert.Equal(cpu, values.GetValueOrDefault(CpuQuota.QuotaKey));
        Assert.Equal(memory, values.GetValueOrDefault(RamQuota.QuotaKey));
        Assert.Equal(instances, values.GetValueOrDefault(WorkloadInstancesQuota.QuotaKey));
        Assert.Equal(services, values.GetValueOrDefault(WebServiceCountQuota.QuotaKey));
    }
}
