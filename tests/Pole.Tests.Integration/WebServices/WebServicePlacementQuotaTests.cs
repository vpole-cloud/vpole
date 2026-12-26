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
    [Fact]
    public async Task Delete_ReleasesOnlyTheUsageOfThatService_Once()
    {
        var (_, second) = await CreateOnTwoTargetsAsync();
        await AssertUsageAsync(1250, 1280, 5, 2);

        (await Mediator.Send(new DeleteWebServiceRequest(second.WebServiceId, Data.TenantId, Data.User)))
            .AssertSuccess();
        await AssertUsageAsync(500, 512, 2, 1);

        (await Mediator.Send(new DeleteWebServiceRequest(second.WebServiceId, Data.TenantId, Data.User)))
            .AssertSuccess();
        await AssertUsageAsync(500, 512, 2, 1);
    }

    [Fact]
    public async Task PlacementChanges_ChargeTheResolvedProfileAndReplicasOfThatServiceOnly()
    {
        var (first, second) = await CreateOnTwoTargetsAsync();
        var changed = second.Placement;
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

        (await Mediator.Send(Scale(second, 4, profileId))).AssertSuccess();
        await AssertUsageAsync(2500, 3584, 6, 2);

        (await Mediator.Send(Autoscale(second, replicas: 4, maxReplicas: 5))).AssertSuccess();
        // The omitted compute profile keeps the one chosen before.
        await AssertUsageAsync(3000, 4352, 7, 2);

        (await Mediator.Send(new DeleteWebServiceRequest(first.WebServiceId, Data.TenantId, Data.User)))
            .AssertSuccess();
        await AssertUsageAsync(2500, 3840, 5, 1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task StaleUpdate_RollsBackQuotaAndCancelsReservation(int replicas)
    {
        var created = await CreateAsync();
        var load = Services.GetRequiredService<LoadResourceDeploymentSet>();
        var reads = 0;
        LoadResourceDeploymentSet interleavedLoad = async (request, token) =>
        {
            var stale = await load(request, token);
            // The handler retries, so every attempt has to see a change after its read.
            reads++;
            await AdvanceRevisionsAsync(created.WebServiceId, token);
            return stale;
        };
        var handler = ActivatorUtilities.CreateInstance<UpdateWebServiceHandler>(Services, interleavedLoad);

        var result = await handler.HandleAsync(Scale(created, replicas));

        Assert.IsType<UpdateWebServiceError>(result.Value);
        Assert.Equal(3, reads);
        await AssertUsageAsync(500, 512, 2, 1);
        Assert.Equal(2, (await LoadDeploymentAsync(created)).FixedReplicas);
        Assert.Equal(replicas > 2 ? reads : 0, await CountReservationsAsync(QuotaReservationStateKinds.Cancelled));
        Assert.Equal(0, await CountReservationsAsync(QuotaReservationStateKinds.Active));
    }

    [Fact]
    public async Task Update_AfterConcurrentScaling_ChargesOnlyTheFinalReplicas()
    {
        var created = await CreateAsync();
        var load = Services.GetRequiredService<LoadResourceDeploymentSet>();
        var reads = 0;
        LoadResourceDeploymentSet scaleAfterFirstRead = async (request, token) =>
        {
            var snapshot = await load(request, token);
            if (++reads == 1)
                (await Mediator.Send(Scale(created, 3), token)).AssertSuccess();
            return snapshot;
        };
        var handler = ActivatorUtilities.CreateInstance<UpdateWebServiceHandler>(Services, scaleAfterFirstRead);

        var result = await handler.HandleAsync(Scale(created, 4));

        Assert.Equal(4, Assert.IsType<UpdateWebServiceResponse>(result.Value).Placement.FixedReplicas);
        Assert.Equal(2, reads);
        await AssertUsageAsync(1000, 1024, 4, 1);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(int.MaxValue, 3)]
    public async Task Deletion_ReleasesUsageOnlyWhenItIsAccepted(int advances, int expectedReads)
    {
        var created = await CreateAsync();
        var load = Services.GetRequiredService<LoadResourceDeploymentSet>();
        var reads = 0;
        LoadResourceDeploymentSet advanceAfterRead = async (request, token) =>
        {
            var snapshot = await load(request, token);
            if (++reads <= advances)
                await AdvanceRevisionsAsync(created.WebServiceId, token);
            return snapshot;
        };
        var handler = ActivatorUtilities.CreateInstance<DeleteWebServiceHandler>(Services, advanceAfterRead);

        var result = await handler.HandleAsync(
            new DeleteWebServiceRequest(created.WebServiceId, Data.TenantId, Data.User));

        Assert.Equal(expectedReads, reads);
        if (advances == 1)
        {
            Assert.IsType<DeleteWebServiceResponse>(result.Value);
            await AssertUsageAsync(0, 0, 0, 0);
            return;
        }

        Assert.IsType<DeleteWebServiceError>(result.Value);
        Assert.Equal(ResourceDeploymentOperation.Apply, (await LoadDeploymentAsync(created)).DesiredOperation);
        await AssertUsageAsync(500, 512, 2, 1);
    }

    [Theory]
    [InlineData("redeploy")]
    [InlineData("rollback")]
    [InlineData("image-tag")]
    public async Task Release_KeepsThePlacementItsReplicasAndUsage(string action)
    {
        var created = await CreateAsync();
        await Fixture.Database
            .WebServiceReleases()
            .UpdateOneAsync(
                item => item.WebServiceId == created.WebServiceId && item.ResourceRevision == 1,
                Builders<WebServiceRelease>.Update
                    .Set(item => item.Outcome, WebServiceReleaseOutcome.Succeeded)
                    .Set(item => item.CompletedAtUtc, DateTime.UtcNow));
        (await Mediator.Send(Scale(created, 3))).AssertSuccess();

        PlacementSummaryDto placement;
        switch (action)
        {
            case "redeploy":
                var redeployed = (await Mediator.Send(
                    new RedeployWebServiceRequest(
                        created.WebServiceId,
                        Data.TenantId,
                        ExpectedRevision: 2,
                        User: Data.User))).AssertSuccess();
                placement = Assert.IsType<RedeployWebServiceResponse>(redeployed.Value).Placement;
                break;
            case "rollback":
                placement = (await Mediator.Send(
                        new RollbackWebServiceRequest(
                            created.WebServiceId,
                            new RollbackWebServiceRequestBody(1, 2),
                            Data.TenantId,
                            Data.User))).AssertSuccess()
                    .Placement;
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
                placement = Assert.IsType<UpdateWebServiceImageTagResponse>(updated.Value).Placement;
                break;
        }

        Assert.Equal(created.Placement.DeploymentId, placement.DeploymentId);
        Assert.Equal(3, placement.FixedReplicas);
        await AssertUsageAsync(750, 768, 3, 1);
        var release = await Fixture.Database
            .WebServiceReleases()
            .Find(item => item.WebServiceId == created.WebServiceId && item.ResourceRevision == 3)
            .SingleAsync();
        Assert.Equal(placement.DeploymentId, release.Deployment.ResourceDeploymentId);
    }

    [Fact]
    public async Task ConcurrentScalingOfTwoServices_CannotOvercommitOrLeaveActiveReservations()
    {
        var (firstService, secondService) = await CreateOnTwoTargetsAsync();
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
            var snapshot = await load(request, token);
            if (Interlocked.Increment(ref readCount) == 2)
                bothSnapshotsLoaded.SetResult();
            await bothSnapshotsLoaded.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            return snapshot;
        };
        using var firstScope = Services.CreateScope();
        using var secondScope = Services.CreateScope();
        // The handlers run without the Mediator pipeline, which would establish the caller's active tenant.
        foreach (var scope in new[] { firstScope, secondScope })
            scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>().Current = new TenantContext(
                Data.TenantId,
                "Test",
                TenantRole.Member,
                ResourceGroupRoles.None);
        var first = ActivatorUtilities.CreateInstance<UpdateWebServiceHandler>(
            firstScope.ServiceProvider,
            synchronizedLoad);
        var second = ActivatorUtilities.CreateInstance<UpdateWebServiceHandler>(
            secondScope.ServiceProvider,
            synchronizedLoad);

        var results = await Task.WhenAll(
            first.HandleAsync(Scale(firstService, 4)),
            second.HandleAsync(Scale(secondService, 5)));

        Assert.Single(results, result => result.Value is UpdateWebServiceResponse);
        Assert.Single(results, result => result.Value is UpdateWebServiceError);
        await AssertUsageAsync(1750, 1792, 7, 2);
        Assert.Equal(0, await CountReservationsAsync(QuotaReservationStateKinds.Active));
        var persisted = await DbContext.ResourceDeployments.Find(item => item.TenantId == Data.TenantId).ToListAsync();
        Assert.Equal(7, persisted.Sum(item => item.FixedReplicas));
    }

    [Fact]
    public async Task Scaling_StillChargesAFailedPlacement()
    {
        var created = await CreateAsync();
        var original = await DbContext.ResourceDeployments
            .Find(item => item.Id == created.Placement.DeploymentId)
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

        var updated = (await Mediator.Send(Autoscale(created, replicas: 2, maxReplicas: 4))).AssertSuccess();

        Assert.Equal(2, updated.Placement.FixedReplicas);
        await AssertUsageAsync(1000, 1024, 4, 1);
    }

    private async Task<CreateWebServiceResponse> CreateAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        return (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
    }

    /// <summary>Two replicas on the default target and three on another one.</summary>
    private async Task<(CreateWebServiceResponse First, CreateWebServiceResponse Second)> CreateOnTwoTargetsAsync()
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
        var first = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id, "first"))).AssertSuccess();
        var request = Data.CreateWebServiceRequest(group.Id, "second");
        var second = (await Mediator.Send(
            request with
            {
                Body = request.Body with
                {
                    Placement = new WebServicePlacementRequest(DeploymentTargetId: secondTargetId),
                    Replicas = 3,
                },
            })).AssertSuccess();
        return (first, second);
    }

    private UpdateWebServiceRequest Scale(
        CreateWebServiceResponse service,
        int replicas,
        string? computeProfileId = null) => new(
        service.WebServiceId,
        new UpdateWebServiceRequestBody(
            TestData.ValidWebServiceSpec(),
            [],
            WebServiceExposureMode.Public,
            replicas,
            computeProfileId),
        Data.TenantId,
        Data.User);

    private UpdateWebServiceRequest Autoscale(
        CreateWebServiceResponse service,
        int replicas,
        int maxReplicas) => new(
        service.WebServiceId,
        new UpdateWebServiceRequestBody(
            TestData.ValidWebServiceSpec() with
            {
                Autoscaling = new AutoscalingSpecDto(1, maxReplicas, new AutoscalingMetricDto("cpu", 80)),
            },
            [],
            WebServiceExposureMode.Public,
            Replicas: replicas),
        Data.TenantId,
        Data.User);

    private Task<ResourceDeployment> LoadDeploymentAsync(CreateWebServiceResponse service) => DbContext
        .ResourceDeployments
        .Find(item => item.ResourceId == service.WebServiceId)
        .SingleAsync();

    private Task<long> CountReservationsAsync(string state) => Fixture.Database
        .GetCollection<QuotaReservation>("QuotaReservations")
        .CountDocumentsAsync(item => item.TenantId == Data.TenantId && item.State.Kind == state);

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
