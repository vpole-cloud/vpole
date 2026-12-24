// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Domain;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Endpoints.Deployments;
using Pole.Features.WebServices.Application.Endpoints.Releases;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

[Collection(IntegrationTestCollection.Global3)]
public sealed class WebServiceAuditTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture)
{
    [Fact]
    public async Task Deletion_request_records_the_user_once_and_the_record_outlives_the_service()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id, "orders"))).AssertSuccess();
        var before = (await RecordsAsync(created.WebServiceId)).Select(item => item.Id).ToHashSet();

        (await Mediator.Send(new DeleteWebServiceRequest(created.WebServiceId, Data.TenantId, Data.User)))
            .AssertSuccess();
        (await Mediator.Send(new DeleteWebServiceRequest(created.WebServiceId, Data.TenantId, Data.User)))
            .AssertSuccess();
        await Fixture.Database.WebServices().DeleteOneAsync(service => service.Id == created.WebServiceId);

        var record = Assert.Single(await RecordsAsync(created.WebServiceId), item => !before.Contains(item.Id));
        Assert.Equal("pole/web-service.deletion-requested", record.ActionId);
        Assert.Equal(Data.TenantId, record.TenantId);
        Assert.Equal(new UserAuditActorRecord(Data.UserId, Data.UserEmail), record.Actor);
        Assert.Equal(AuditRecordVisibility.ResourceReaders, record.Visibility);
        Assert.Equal(
            [new AuditSubjectRecord("pole/web-service", created.WebServiceId, "orders", group.Id, null)],
            record.Subjects);
        Assert.Empty(record.Changes);
    }

    [Fact]
    public async Task Deployment_changes_name_the_deployment_and_record_replica_values()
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
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();

        var added = (await Mediator.Send(
                new AddWebServiceDeploymentRequest(
                    created.WebServiceId,
                    new WebServiceDeploymentTargetRequest(secondTargetId, 3),
                    Data.TenantId,
                    Data.User)))
            .AssertSuccess<AddWebServiceDeploymentOutcome>();
        var deployment = Assert.IsType<PlacementSummaryDto>(added.Value);
        (await Mediator.Send(
                new UpdateWebServiceDeploymentRequest(
                    created.WebServiceId,
                    deployment.DeploymentId,
                    new UpdateWebServiceDeploymentBody(4),
                    Data.TenantId,
                    Data.User)))
            .AssertSuccess();
        (await Mediator.Send(
                new DeleteWebServiceDeploymentRequest(
                    created.WebServiceId,
                    deployment.DeploymentId,
                    Data.TenantId,
                    Data.User)))
            .AssertSuccess();

        var records = (await RecordsAsync(created.WebServiceId)).Skip(1).ToArray();
        Assert.Equal(
            [
                "pole/web-service.deployment-added",
                "pole/web-service.deployment-updated",
                "pole/web-service.deployment-removed",
            ],
            records.Select(record => record.ActionId));
        var subject = new AuditSubjectRecord("pole/resource-deployment", deployment.DeploymentId, secondTargetId, group.Id, null);
        Assert.All(records, record => Assert.Equal(subject, record.Subjects[1]));
        Assert.Contains(new AuditChangeRecord("replicas", new AuditChangeValuesRecord(null, "3")), records[0].Changes);
        Assert.Equal(
            [new AuditChangeRecord("replicas", new AuditChangeValuesRecord("3", "4"))],
            records[1].Changes);
        Assert.Empty(records[2].Changes);
    }

    [Fact]
    public async Task Rollback_records_the_restored_image_tag()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
        await Fixture.Database
            .WebServiceReleases()
            .UpdateOneAsync(
                item => item.WebServiceId == created.WebServiceId && item.ResourceRevision == 1,
                Builders<WebServiceRelease>.Update
                    .Set(item => item.Outcome, WebServiceReleaseOutcome.Succeeded)
                    .Set(item => item.CompletedAtUtc, DateTime.UtcNow));
        var spec = TestData.ValidWebServiceSpec();
        (await Mediator.Send(
                new UpdateWebServiceRequest(
                    created.WebServiceId,
                    new UpdateWebServiceRequestBody(
                        spec with { Image = spec.Image! with { Tag = "1.28" } },
                        [],
                        WebServiceExposureMode.Public),
                    Data.TenantId,
                    Data.User)))
            .AssertSuccess();
        (await Mediator.Send(
                new RollbackWebServiceRequest(
                    created.WebServiceId,
                    new RollbackWebServiceRequestBody(1, 2),
                    Data.TenantId,
                    Data.User)))
            .AssertSuccess();

        var records = await RecordsAsync(created.WebServiceId);
        Assert.Equal(
            [new AuditChangeRecord("image.tag", new AuditChangeValuesRecord("1.27", "1.28"))],
            records[1].Changes);
        var rollback = records[2];
        Assert.Equal("pole/web-service.rolled-back", rollback.ActionId);
        Assert.Equal(
            [new AuditChangeRecord("image.tag", new AuditChangeValuesRecord("1.28", "1.27"))],
            rollback.Changes);
    }

    [Fact]
    public async Task Internet_access_is_recorded_and_a_rollback_does_not_reopen_it()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var request = Data.CreateWebServiceRequest(group.Id);
        var open = TestData.ValidWebServiceSpec() with { InternetAccess = true };
        var created = (await Mediator.Send(request with { Body = request.Body with { Spec = open } })).AssertSuccess();
        await Fixture.Database
            .WebServiceReleases()
            .UpdateOneAsync(
                item => item.WebServiceId == created.WebServiceId && item.ResourceRevision == 1,
                Builders<WebServiceRelease>.Update
                    .Set(item => item.Outcome, WebServiceReleaseOutcome.Succeeded)
                    .Set(item => item.CompletedAtUtc, DateTime.UtcNow));
        (await Mediator.Send(
                new UpdateWebServiceRequest(
                    created.WebServiceId,
                    new UpdateWebServiceRequestBody(
                        open with { Image = open.Image! with { Tag = "1.28" }, InternetAccess = false },
                        [],
                        WebServiceExposureMode.Public),
                    Data.TenantId,
                    Data.User)))
            .AssertSuccess();
        (await Mediator.Send(
                new RollbackWebServiceRequest(
                    created.WebServiceId,
                    new RollbackWebServiceRequestBody(1, 2),
                    Data.TenantId,
                    Data.User)))
            .AssertSuccess();

        var records = await RecordsAsync(created.WebServiceId);
        Assert.Contains(
            new AuditChangeRecord("internetAccess", new AuditChangeValuesRecord(null, "true")),
            records[0].Changes);
        Assert.Contains(
            new AuditChangeRecord("internetAccess", new AuditChangeValuesRecord("true", "false")),
            records[1].Changes);
        Assert.Equal(
            [new AuditChangeRecord("image.tag", new AuditChangeValuesRecord("1.28", "1.27"))],
            records[2].Changes);
        var service = await Fixture.Database
            .WebServices()
            .Find(item => item.Id == created.WebServiceId)
            .SingleAsync();
        Assert.False(service.Spec.InternetAccess);
    }

    [Fact]
    public async Task A_service_stored_before_internet_access_reads_as_closed()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
        var removed = await Fixture.Database
            .WebServices()
            .UpdateOneAsync(
                item => item.Id == created.WebServiceId,
                Builders<WebService>.Update.Unset(item => item.Spec.InternetAccess));
        Assert.Equal(1, removed.ModifiedCount);

        var service = await Fixture.Database
            .WebServices()
            .Find(item => item.Id == created.WebServiceId)
            .SingleAsync();

        Assert.False(service.Spec.InternetAccess);
    }

    [Fact]
    public async Task User_image_tag_change_without_a_user_identity_is_rejected_and_not_recorded()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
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

        var outcome = await handler.HandleAsync(
            new UpdateWebServiceImageTagRequest(
                created.WebServiceId,
                new UpdateWebServiceImageTagRequestBody("1.28", "manual"),
                Data.TenantId,
                ActorUserId: new ClaimValue<string?>(null)));

        var error = Assert.IsType<UpdateWebServiceImageTagError>(outcome.Value);
        var state = Assert.IsType<WebServiceImageTagStateError>(error.Value);
        var authorization = Assert.IsType<WebServiceImageTagAuthorizationError>(state.Value);
        Assert.IsType<WebServiceImageTagUnauthorized>(authorization.Value);
        Assert.Equal(
            ["pole/web-service.created"],
            (await RecordsAsync(created.WebServiceId)).Select(record => record.ActionId));
    }

    private Task<List<TenantAuditRecord>> RecordsAsync(string webServiceId) =>
        Fixture.Database.AuditRecordsForAsync(Data.TenantId, webServiceId);
}
