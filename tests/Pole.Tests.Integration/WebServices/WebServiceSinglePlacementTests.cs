// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

/// <summary>
///     No request can ask for a second placement, so these tests call the placement capability directly: storage has to
///     refuse it whatever a caller does.
/// </summary>
[Collection(IntegrationTestCollection.Global3)]
public sealed class WebServiceSinglePlacementTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture)
{
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.ActAs(Data.User);
    }

    [Fact]
    public async Task A_second_placement_on_another_target_is_refused_and_leaves_no_quota_behind()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Name).ToCommand())).AssertSuccess();
        var targetId = await AddTargetAsync();
        var request = Placement(created.WebServiceId, group.Id, targetId);

        var error = await Assert.ThrowsAnyAsync<MongoException>(() => CreateWithQuotaAsync(
            request,
            new UpdateQuotaMutation<WebServiceQuotaInput>(Quota(replicas: 2), Quota(replicas: 4))));

        Assert.Contains("UX_ResourceDeployments_Tenant_PlacementKey", error.Message);
        var stored = await DbContext.ResourceDeployments
            .Find(item => item.ResourceId == created.WebServiceId)
            .SingleAsync();
        Assert.Equal(created.Placement!.DeploymentId, stored.Id);
        Assert.Equal(ResourcePlacementCapability.SingleTarget, stored.PlacementCapability);
        await AssertInstancesAsync(2);
    }

    [Fact]
    public async Task Racing_placements_on_two_targets_leave_one()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Name).ToCommand())).AssertSuccess();
        var targetId = await AddTargetAsync();
        // The service itself stays registered, so only the placement is missing when both writers start.
        await DbContext.ResourceDeployments.DeleteOneAsync(item => item.ResourceId == created.WebServiceId);
        var requests = new[]
        {
            Placement(created.WebServiceId, group.Id, TestData.DefaultDeploymentTargetId),
            Placement(created.WebServiceId, group.Id, targetId),
        };

        var results = await Task.WhenAll(
            requests.Select(async request =>
            {
                using var session = await DbContext.Client.StartSessionAsync();
                try
                {
                    var outcome = await session.WithTransactionAsync((handle, token) =>
                        Services.GetRequiredService<CreateResourceDeployment>()(request, handle, token));
                    return outcome.Value;
                }
                catch (MongoException exception)
                {
                    return exception;
                }
            }));

        var winner = Assert.Single(results.OfType<PlacementSummaryDto>());
        Assert.Contains(
            "UX_ResourceDeployments_Tenant_PlacementKey",
            Assert.Single(results.OfType<MongoException>()).Message);
        Assert.Equal(
            winner.DeploymentId,
            (await DbContext.ResourceDeployments.Find(item => item.ResourceId == created.WebServiceId).SingleAsync())
            .Id);
    }

    [Fact]
    public async Task A_capability_other_than_the_registered_one_is_refused()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Name).ToCommand())).AssertSuccess();
        var targetId = await AddTargetAsync();
        var request = Placement(created.WebServiceId, group.Id, targetId) with
        {
            PlacementCapability = ResourcePlacementCapability.MultiTarget,
        };

        await Assert.ThrowsAsync<ArgumentException>(() => CreateWithQuotaAsync(
            request,
            new UpdateQuotaMutation<WebServiceQuotaInput>(Quota(replicas: 2), Quota(replicas: 4))));

        Assert.Equal(
            1,
            await DbContext.ResourceDeployments.CountDocumentsAsync(item => item.ResourceId == created.WebServiceId));
        await AssertInstancesAsync(2);
    }

    private Task<CreateResourceDeploymentOutcome>
        CreateWithQuotaAsync(CreateResourceDeploymentRequest request, QuotaMutation<WebServiceQuotaInput> mutation) =>
        Services.GetRequiredService<IQuotaAdmissionExecutor>()
            .ExecuteOutcomeAsync(
                new ExecuteQuotaAdmissionRequest<WebServiceQuotaInput, CreateResourceDeploymentOutcome>(
                    Data.TenantId,
                    WebServiceQuotaResourceKey.Create(request.ResourceId),
                    mutation,
                    error => throw new InvalidOperationException($"Unexpected quota error {error.Value}."),
                    async (transaction, token) => transaction.Commit(
                        await Services.GetRequiredService<CreateResourceDeployment>()(
                            request,
                            transaction.Session,
                            token))));

    private CreateResourceDeploymentRequest Placement(
        string serviceId,
        string groupId,
        string targetId) => new(
        ObjectId.GenerateNewId().ToString(),
        Data.TenantId,
        WebServiceResourceDeployment.ResourceType,
        serviceId,
        groupId,
        IsolationScopeId: null,
        new ResolvedResourceDeploymentTarget(targetId, WorkloadConfigurationRevision: 1, Ingress: null),
        ResourceDeploymentTestData.ContractCompute(targetId, computeProfileId: TestData.DefaultComputeProfileId),
        Storage: null,
        ResourcePlacementCapability.SingleTarget,
        FixedReplicas: 2);

    private static WebServiceQuotaInput Quota(int replicas) => WebServiceQuotaInput.Create(
        250,
        256,
        TestData.ValidWebServiceSpec().ToDomain(),
        replicas);

    private async Task<string> AddTargetAsync()
    {
        var id = ObjectId.GenerateNewId().ToString();
        Services.GetRequiredService<TestDeploymentTargetLookup>().AddEligibleTarget(id, "apps.second.test.local");
        await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .ReplaceOneAsync(
                profile => profile.Id == TestData.DefaultComputeProfileId,
                TestData.SeedComputeProfile(deploymentTargetIds: [TestData.DefaultDeploymentTargetId, id]));
        return id;
    }

    private async Task AssertInstancesAsync(long expected)
    {
        var usage = await Fixture.Database
            .GetCollection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(item => item.TenantId == Data.TenantId)
            .SingleAsync();
        Assert.Equal(expected, usage.Values.Single(item => item.Key == WorkloadInstancesQuota.QuotaKey).Value);
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<QuotaReservation>("QuotaReservations")
                .CountDocumentsAsync(item => item.TenantId == Data.TenantId &&
                    item.State.Kind == QuotaReservationStateKinds.Active));
    }
}
