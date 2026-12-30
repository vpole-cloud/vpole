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
using Pole.Features.WebServices.Application.Commands;
using Pole.Mediator;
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
    private Func<ResourceDeploymentPlanningRequest, CancellationToken, Task>? _afterRead;

    protected override void ConfigureServices(IServiceCollection services) =>
        services.AfterPlacementRead((request, ct) => _afterRead?.Invoke(request, ct) ?? Task.CompletedTask);

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.ActAs(Data.User);
    }

    [Fact]
    public async Task Delete_ReleasesOnlyTheUsageOfThatService_Once()
    {
        var (_, second) = await CreateTwoAsync();
        await AssertUsageAsync(1250, 1280, 5, 2);

        (await Mediator.Send(Data.DeleteWebService("second"))).AssertSuccess();
        await AssertUsageAsync(500, 512, 2, 1);

        (await Mediator.Send(Data.DeleteWebService("second"))).AssertSuccess();
        await AssertUsageAsync(500, 512, 2, 1);
    }

    [Fact]
    public async Task PlacementChanges_ChargeTheResolvedProfileAndReplicasOfThatServiceOnly()
    {
        var (first, second) = await CreateTwoAsync();
        var changed = second.Placement!;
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

        (await Mediator.Send(Scale(4, "second", "profile-" + profileId))).AssertSuccess();
        await AssertUsageAsync(2500, 3584, 6, 2);

        (await Mediator.Send(Autoscale(replicas: 4, maxReplicas: 5, "second"))).AssertSuccess();
        // The omitted compute profile keeps the one chosen before.
        await AssertUsageAsync(3000, 4352, 7, 2);

        (await Mediator.Send(Data.DeleteWebService("first"))).AssertSuccess();
        await AssertUsageAsync(2500, 3840, 5, 1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task StaleUpdate_RollsBackQuotaAndCancelsReservation(int replicas)
    {
        var created = await CreateAsync();
        var reads = 0;
        // The command retries, so every attempt has to see a change after its read.
        _afterRead = async (_, token) =>
        {
            reads++;
            await AdvanceRevisionsAsync(created.WebServiceId, token);
        };

        (await Mediator.Send(Scale(replicas))).AssertFailure();

        Assert.Equal(3, reads);
        await AssertUsageAsync(500, 512, 2, 1);
        Assert.Equal(2, (await LoadDeploymentAsync(created)).FixedReplicas);
        Assert.Equal(replicas > 2 ? reads : 0, await CountReservationsAsync(QuotaReservationStateKinds.Cancelled));
        Assert.Equal(0, await CountReservationsAsync(QuotaReservationStateKinds.Active));
    }

    [Fact]
    public async Task Update_AfterConcurrentScaling_ChargesOnlyTheFinalReplicas()
    {
        await CreateAsync();
        var reads = 0;
        _afterRead = async (_, token) =>
        {
            if (++reads == 1)
                (await OtherUser().Send(Scale(3), token)).AssertSuccess();
        };

        var result = await Mediator.Send(Scale(4));

        Assert.Equal(4, result.AssertSuccess().Placement!.FixedReplicas);
        // One read of the other user, and two of this one.
        Assert.Equal(3, reads);
        await AssertUsageAsync(1000, 1024, 4, 1);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(int.MaxValue, 3)]
    public async Task Deletion_ReleasesUsageOnlyWhenItIsAccepted(int advances, int expectedReads)
    {
        var created = await CreateAsync();
        var reads = 0;
        _afterRead = async (_, token) =>
        {
            if (++reads <= advances)
                await AdvanceRevisionsAsync(created.WebServiceId, token);
        };

        var result = await Mediator.Send(Data.DeleteWebService("web-api"));

        Assert.Equal(expectedReads, reads);
        if (advances == 1)
        {
            result.AssertSuccess();
            await AssertUsageAsync(0, 0, 0, 0);
            return;
        }

        result.AssertFailure();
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
        (await Mediator.Send(Scale(3))).AssertSuccess();

        PlacementSummaryDto placement;
        switch (action)
        {
            case "redeploy":
                var redeployed = (await Mediator.Send(
                        new RedeployWebServiceRequest("web-api", Data.TenantId, ExpectedRevision: 2, User: Data.User)))
                    .AssertSuccess();
                placement = Assert.IsType<RedeployWebServiceResponse>(redeployed.Value).Placement;
                break;
            case "rollback":
                placement = (await Mediator.Send(
                        new RollbackWebServiceRequest(
                            "web-api",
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

        Assert.Equal(created.Placement!.DeploymentId, placement.DeploymentId);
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
        await CreateTwoAsync();
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    Data.TenantId,
                    QuotaDelta.From(CpuQuota.QuotaKey, 1750),
                    DateTime.UtcNow));
        var bothSnapshotsLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCount = 0;
        _afterRead = async (_, token) =>
        {
            if (Interlocked.Increment(ref readCount) == 2)
                bothSnapshotsLoaded.SetResult();
            await bothSnapshotsLoaded.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
        };

        var results = await Task.WhenAll(OtherUser().Send(Scale(4, "first")), OtherUser().Send(Scale(5, "second")));

        Assert.Single(results, result => Outcome(result) is WebServiceSaved);
        Assert.IsType<QuotaExecutionError>(
            Assert.Single(results.Select(Outcome).OfType<WebServiceCommandError>()).Value);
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
            .Find(item => item.Id == created.Placement!.DeploymentId)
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

        var updated = (await Mediator.Send(Autoscale(replicas: 2, maxReplicas: 4))).AssertSuccess();

        Assert.Equal(2, updated.Placement!.FixedReplicas);
        await AssertUsageAsync(1000, 1024, 4, 1);
    }

    private async Task<WebServiceSaved> CreateAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        return (await Mediator.Send(Data.CreateWebServiceRequest(group.Name).ToCommand())).AssertSuccess();
    }

    /// <summary>A service with two replicas and one with three.</summary>
    private async Task<(WebServiceSaved First, WebServiceSaved Second)> CreateTwoAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var first = (await Mediator.Send(Data.CreateWebServiceRequest(group.Name, "first").ToCommand()))
            .AssertSuccess();
        var request = Data.CreateWebServiceRequest(group.Name, "second");
        var second = (await Mediator.Send(
            (request with
            {
                Body = request.Body with
                {
                    Replicas = 3,
                },
            }).ToCommand())).AssertSuccess();
        return (first, second);
    }

    private ConfigureWebService Scale(
        int replicas,
        string name = "web-api",
        string? computeProfile = null) => Data.UpdateWebService(
        name,
        TestData.ValidWebServiceSpec(),
        replicas: replicas,
        computeProfile: computeProfile);

    private ConfigureWebService Autoscale(
        int replicas,
        int maxReplicas,
        string name = "web-api") => Data.UpdateWebService(
        name,
        TestData.ValidWebServiceSpec() with
        {
            Autoscaling = new AutoscalingSpecDto(1, maxReplicas, new AutoscalingMetricDto("cpu", 80)),
        },
        replicas: replicas);

    /// <summary>The same user in another request, which needs a scope of its own.</summary>
    private IMediator OtherUser() => OtherCaller(Data.User);

    private static object? Outcome(MediatorResult<WebServiceCommandOutcome> result) =>
        Assert.IsType<WebServiceCommandOutcome>(result.Value).Value;

    private Task<ResourceDeployment> LoadDeploymentAsync(WebServiceSaved service) => DbContext.ResourceDeployments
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
