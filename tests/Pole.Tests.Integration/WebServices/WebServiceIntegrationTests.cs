// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Domains.Domain;
using Pole.Features.Events.Abstractions;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Deployments;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Endpoints.Deployments;
using Pole.Features.WebServices.Application.Endpoints.Deployments.Hostnames;
using Pole.Features.WebServices.Application.Lifecycle;
using Pole.Features.WebServices.Domain;
using Pole.Features.WebServices.Events;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

[Collection(IntegrationTestCollection.Global2)]
public sealed class WebServiceIntegrationTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture)
{
    [Fact]
    public async Task Update_PrivateToPublic_AdmitsTargetsAndCreatesGeneratedHostname()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var template = Data.CreateWebServiceRequest(group.Id);
        var created = (await Mediator.Send(
            template with
            {
                Body = template.Body with { Exposure = WebServiceExposureMode.Private },
            })).AssertSuccess();
        Assert.Null(Assert.Single(created.Deployments).Ingress);

        var updated = (await Mediator.Send(
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(TestData.ValidWebServiceSpec(), [], WebServiceExposureMode.Public),
                Data.TenantId,
                Data.User))).AssertSuccess();

        var service = await Fixture.Database.WebServices().Find(item => item.Id == created.WebServiceId).SingleAsync();
        var deployment = Assert.Single(updated.Deployments);
        Assert.Equal(WebServiceExposureMode.Public, service.Exposure.Mode);
        Assert.Single(deployment.Ingress!.Hostnames);
        Assert.Single(
            await Fixture.Database
                .GetCollection<HostnameBinding>("HostnameBindings")
                .Find(binding => binding.ResourceId == created.WebServiceId)
                .ToListAsync());
        var release = await Fixture.Database
            .WebServiceReleases()
            .Find(item => item.WebServiceId == created.WebServiceId && item.ResourceRevision == 2)
            .SingleAsync();
        Assert.Equal(WebServiceExposureMode.Public, release.Exposure.Mode);
    }

    [Fact]
    public async Task Update_PublicToPrivate_ReleasesHostnameOnlyAfterAppliedRevocation()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var template = Data.CreateWebServiceRequest(group.Id);
        var created = (await Mediator.Send(
            template with
            {
                Body = template.Body with { Exposure = WebServiceExposureMode.Public },
            })).AssertSuccess();

        var privateUpdate = (await Mediator.Send(
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(TestData.ValidWebServiceSpec(), [], WebServiceExposureMode.Private),
                Data.TenantId,
                Data.User))).AssertSuccess();
        var deployment = Assert.Single(privateUpdate.Deployments);
        var hostnameBindings = Fixture.Database.GetCollection<HostnameBinding>("HostnameBindings");
        Assert.Null(deployment.Ingress);
        Assert.Single(await hostnameBindings.Find(binding => binding.ResourceId == created.WebServiceId).ToListAsync());

        var completion = await Services.GetRequiredService<CompleteWebServiceDeployment>()(
            Data.TenantId,
            created.WebServiceId,
            new WebServiceDeploymentCompletion(
                deployment.DeploymentId,
                group.Id,
                privateUpdate.ResourceRevision,
                deployment.DesiredGeneration,
                WebServiceReleaseDeploymentOperation.Apply,
                Succeeded: true,
                Retryable: false,
                DateTime.UtcNow,
                FailureCode: null,
                FailureMessage: null,
                EventCore.Create(Data.TenantId)));

        Assert.IsType<WebServiceDeploymentCompletionRecorded>(completion.Value);
        Assert.Empty(await hostnameBindings.Find(binding => binding.ResourceId == created.WebServiceId).ToListAsync());
        var privateService
            = await Fixture.Database.WebServices().Find(item => item.Id == created.WebServiceId).SingleAsync();
        Assert.Equal(WebServiceExposureMode.Private, privateService.Exposure.Mode);
    }

    [Fact]
    public async Task Update_RePublicBeforeOldPrivateCompletion_PreservesCurrentHostnameBinding()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var template = Data.CreateWebServiceRequest(group.Id);
        var created = (await Mediator.Send(
            template with
            {
                Body = template.Body with { Exposure = WebServiceExposureMode.Public },
            })).AssertSuccess();

        var privateUpdate = (await Mediator.Send(
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(TestData.ValidWebServiceSpec(), [], WebServiceExposureMode.Private),
                Data.TenantId,
                Data.User))).AssertSuccess();
        var stalePrivateDeployment = Assert.Single(privateUpdate.Deployments);
        var publicUpdate = (await Mediator.Send(
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(TestData.ValidWebServiceSpec(), [], WebServiceExposureMode.Public),
                Data.TenantId,
                Data.User))).AssertSuccess();
        var publicDeployment = Assert.Single(publicUpdate.Deployments);

        var completion = await Services.GetRequiredService<CompleteWebServiceDeployment>()(
            Data.TenantId,
            created.WebServiceId,
            new WebServiceDeploymentCompletion(
                stalePrivateDeployment.DeploymentId,
                group.Id,
                privateUpdate.ResourceRevision,
                stalePrivateDeployment.DesiredGeneration,
                WebServiceReleaseDeploymentOperation.Apply,
                Succeeded: true,
                Retryable: false,
                DateTime.UtcNow,
                FailureCode: null,
                FailureMessage: null,
                EventCore.Create(Data.TenantId)));

        Assert.IsType<WebServiceDeploymentCompletionRecorded>(completion.Value);
        Assert.NotNull(publicDeployment.Ingress);
        Assert.Single(
            await Fixture.Database
                .GetCollection<HostnameBinding>("HostnameBindings")
                .Find(binding => binding.ResourceId == created.WebServiceId)
                .ToListAsync());
        var current = await Fixture.Database.WebServices().Find(item => item.Id == created.WebServiceId).SingleAsync();
        Assert.Equal(WebServiceExposureMode.Public, current.Exposure.Mode);
    }

    [Fact]
    public async Task ServicesOnTwoTargets_KeepTheirOwnPlacementHostnameAndReleases()
    {
        var secondTargetId = await AddTargetAsync();
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var first = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id, "first"))).AssertSuccess();
        var second = (await Mediator.Send(CreateOn(group.Id, "second", secondTargetId, replicas: 3))).AssertSuccess();
        var untouched = await DbContext.ResourceDeployments
            .Find(item => item.ResourceId == first.WebServiceId)
            .SingleAsync();
        var spec = TestData.ValidWebServiceSpec() with
        {
            Image = new ImageInfoDto("docker.io", "nginx", "1.28"),
        };

        var updated = (await Mediator.Send(
            new UpdateWebServiceRequest(
                second.WebServiceId,
                new UpdateWebServiceRequestBody(spec, [], WebServiceExposureMode.Public),
                Data.TenantId,
                Data.User))).AssertSuccess();

        var placement = Assert.Single(updated.Deployments);
        Assert.Equal(secondTargetId, placement.DeploymentTargetId);
        Assert.Equal(3, placement.FixedReplicas);
        Assert.Equal(2, placement.ResourceRevision);
        var binding = await Fixture.Database
            .GetCollection<HostnameBinding>("HostnameBindings")
            .Find(item => item.DeploymentTargetId == secondTargetId)
            .SingleAsync();
        Assert.Equal(second.WebServiceId, binding.ResourceId);
        Assert.Equal(placement.DeploymentId, binding.ResourceDeploymentId);
        Assert.Equal(
            untouched.Revision,
            (await DbContext.ResourceDeployments.Find(item => item.Id == untouched.Id).SingleAsync()).Revision);
        var releases = await Fixture.Database
            .WebServiceReleases()
            .Find(item => item.TenantId == Data.TenantId)
            .ToListAsync();
        Assert.Equal(
            1,
            Assert.Single(releases, release => release.WebServiceId == first.WebServiceId).ResourceRevision);
        Assert.Equal(2, releases.Count(release => release.WebServiceId == second.WebServiceId));
        Assert.All(
            releases.Where(release => release.WebServiceId == second.WebServiceId),
            release => Assert.Equal(placement.DeploymentId, Assert.Single(release.Deployments).ResourceDeploymentId));
    }

    [Fact]
    public async Task Create_PrivateDoesNotRequirePublicIngressSource()
    {
        var secondTargetId = await AddTargetAsync(publicIngress: false);
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var request = CreateOn(group.Id, "private-only", secondTargetId, replicas: 2);

        var created = (await Mediator.Send(
            request with
            {
                Body = request.Body with { Exposure = WebServiceExposureMode.Private },
            })).AssertSuccess();

        var placement = Assert.Single(created.Deployments);
        Assert.Equal(secondTargetId, placement.DeploymentTargetId);
        Assert.Null(placement.Ingress);
        Assert.Empty(
            await Fixture.Database
                .GetCollection<HostnameBinding>("HostnameBindings")
                .Find(binding => binding.ResourceDeploymentId == placement.DeploymentId)
                .ToListAsync());
    }

    [Fact]
    public async Task AddCustomHostname_PrivateServiceIsRejected()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var template = Data.CreateWebServiceRequest(group.Id);
        var created = (await Mediator.Send(
            template with
            {
                Body = template.Body with { Exposure = WebServiceExposureMode.Private },
            })).AssertSuccess();
        var deployment = Assert.Single(created.Deployments);

        var result = await Mediator.Send(
            new AddWebServiceDeploymentHostnameRequest(
                created.WebServiceId,
                deployment.DeploymentId,
                new AddWebServiceDeploymentHostnameBody(
                    ObjectId.GenerateNewId().ToString(),
                    "custom",
                    "custom-hostname"),
                Data.TenantId,
                Data.User));
        var outcome = result.AssertSuccess();

        var error = Assert.IsType<WebServiceDeploymentHostnameError>(outcome.Value);
        Assert.IsType<WebServiceHostnameAttachmentUnavailable>(error.Value);
    }

    [Fact]
    public async Task Create_OnATargetThatRefusesNewWorkloads_PersistsNothing()
    {
        var secondTargetId = await AddTargetAsync();
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        Services.GetRequiredService<TestDeploymentTargetLookup>().RejectNewWorkloads = true;

        var result = await Mediator.Send(CreateOn(group.Id, "refused", secondTargetId, replicas: 3));

        var error = Assert.IsType<CreateWebServiceError>(result.AssertHandlerOutcome().Value);
        var placement = Assert.IsType<CreateWebServicePlacementError>(error.Value);
        Assert.Equal(
            secondTargetId,
            Assert.IsType<CreateWebServiceTargetUnavailable>(placement.Value).DeploymentTargetId);
        Assert.Empty(
            await DbContext.ResourceDeployments.Find(item => item.TenantId == Data.TenantId).ToListAsync());
        Assert.Empty(
            await Fixture.Database.WebServiceReleases().Find(item => item.TenantId == Data.TenantId).ToListAsync());
    }

    [Fact]
    public async Task SharedUpdate_AdvancesEveryDeploymentAndCreatesAggregateRelease()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
        var spec = TestData.ValidWebServiceSpec() with
        {
            Image = new ImageInfoDto("docker.io", "nginx", "1.28"),
        };

        var result = await Mediator.Send(
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(spec, ["stable"], WebServiceExposureMode.Public),
                Data.TenantId,
                Data.User));
        var updated = result.AssertSuccess();
        Assert.Equal(2, updated.ResourceRevision);
        Assert.All(updated.Deployments, deployment => Assert.Equal(2, deployment.ResourceRevision));
        var release = await Fixture.Database
            .WebServiceReleases()
            .Find(item => item.WebServiceId == created.WebServiceId && item.ResourceRevision == 2)
            .SingleAsync();
        Assert.Equal(WebServiceReleaseAction.Update, release.Action);
        Assert.Equal(updated.Deployments.Count, release.Deployments.Count);
    }

    [Fact]
    public async Task RetryDeployment_CreatesNewRelease_ThatCanCompleteSuccessfully()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
        var deployment = await DbContext.ResourceDeployments
            .Find(item => item.Id == created.Deployments.Single().DeploymentId)
            .SingleAsync();
        var startedAtUtc = deployment.UpdatedAtUtc;
        var claimId = ObjectId.GenerateNewId().ToString();
        var ready = deployment.MarkRuntimeCellReady(deployment.UpdatedAtUtc);
        var failed = ready
            .Start(
                deployment.DesiredGeneration,
                ResourceDeploymentOperation.Apply,
                claimId,
                startedAtUtc,
                startedAtUtc.AddMinutes(1))
            .Fail(
                deployment.DesiredGeneration,
                ResourceDeploymentOperation.Apply,
                claimId,
                "Transient",
                "Retry this deployment.",
                retryable: true,
                startedAtUtc,
                startedAtUtc);
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deployment.Id, failed);

        var result = await Mediator.Send(
            new RetryWebServiceDeploymentRequest(
                created.WebServiceId,
                deployment.Id,
                new RetryWebServiceDeploymentBody(failed.Revision, "Apply"),
                Data.TenantId,
                Data.User));
        var retried = result.AssertSuccess();

        Assert.Equal(2, retried.ResourceRevision);
        Assert.Equal(ResourceDeploymentStatus.Pending, retried.Status);
        var release = await Fixture.Database
            .WebServiceReleases()
            .Find(item => item.WebServiceId == created.WebServiceId && item.ResourceRevision == 2)
            .SingleAsync();
        Assert.Equal(WebServiceReleaseAction.RetryDeployment, release.Action);
        var retryRecord = (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, created.WebServiceId)).Last();
        Assert.Equal("pole/web-service.deployment-retried", retryRecord.ActionId);
        Assert.Equal(deployment.Id, retryRecord.Subjects[1].Id);
        var entry = Assert.Single(release.Deployments);
        Assert.Equal(WebServiceReleaseDeploymentOutcome.Pending, entry.Outcome);

        var completed = await Services.GetRequiredService<CompleteWebServiceDeployment>()(
            Data.TenantId,
            created.WebServiceId,
            new WebServiceDeploymentCompletion(
                deployment.Id,
                group.Id,
                retried.ResourceRevision,
                retried.DesiredGeneration,
                WebServiceReleaseDeploymentOperation.Apply,
                Succeeded: true,
                Retryable: false,
                DateTime.UtcNow,
                null,
                null,
                EventCore.Create(Data.TenantId)));
        completed.AssertSuccess();

        release = await Fixture.Database.WebServiceReleases().Find(item => item.Id == release.Id).SingleAsync();
        Assert.Equal(WebServiceReleaseOutcome.Succeeded, release.Outcome);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(TestData.DefaultComputeProfileId)]
    public async Task UpdateDeployment_KeepsPlacementValuesWhenTheProfileInUseIsDisabled(string? computeProfileId)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
        var initial = Assert.Single(created.Deployments);
        var before = await DbContext.ResourceDeployments.Find(item => item.Id == initial.DeploymentId).SingleAsync();
        await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .UpdateOneAsync(
                profile => profile.Id == TestData.DefaultComputeProfileId,
                Builders<ComputeProfile>.Update
                    .Set(profile => profile.IsEnabled, false)
                    .Set(profile => profile.DisplayName, "Renamed compute")
                    .Inc(profile => profile.Revision, 1));

        (await Mediator.Send(
            new UpdateWebServiceDeploymentRequest(
                created.WebServiceId,
                initial.DeploymentId,
                new UpdateWebServiceDeploymentBody(initial.FixedReplicas + 1, computeProfileId),
                Data.TenantId,
                Data.User))).AssertSuccess();

        var after = await DbContext.ResourceDeployments.Find(item => item.Id == initial.DeploymentId).SingleAsync();
        Assert.Equal(initial.FixedReplicas + 1, after.FixedReplicas);
        Assert.Equal(
            before.ResolvedPlacement.Compute.ToBsonDocument(),
            after.ResolvedPlacement.Compute.ToBsonDocument());
    }

    [Fact]
    public async Task Delete_RetainsBindingsUntilTerminalDeployment_ThenFinalizesEverything()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
        var deploymentId = Assert.Single(created.Deployments).DeploymentId;

        (await Mediator.Send(new DeleteWebServiceRequest(created.WebServiceId, Data.TenantId, Data.User))).AssertSuccess();
        Assert.Equal(
            1,
            await Fixture.Database
                .GetCollection<HostnameBinding>("HostnameBindings")
                .CountDocumentsAsync(binding => binding.ResourceDeploymentId == deploymentId));
        var deleting = await DbContext.ResourceDeployments.Find(item => item.Id == deploymentId).SingleAsync();
        var startedAtUtc = deleting.UpdatedAtUtc.AddSeconds(1);
        var claimId = ObjectId.GenerateNewId().ToString();
        var deleted = deleting
            .Start(
                deleting.DesiredGeneration,
                ResourceDeploymentOperation.Delete,
                claimId,
                startedAtUtc,
                startedAtUtc.AddMinutes(1))
            .Complete(
                deleting.DesiredGeneration,
                ResourceDeploymentOperation.Delete,
                claimId,
                [],
                startedAtUtc.AddSeconds(1));
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deploymentId, deleted);

        (await Services.GetRequiredService<FinalizeWebServiceDeletion>()(Data.TenantId, created.WebServiceId))
            .AssertSuccess();

        Assert.Equal(
            0,
            await Fixture.Database.WebServices().CountDocumentsAsync(service => service.Id == created.WebServiceId));
        Assert.Equal(
            0,
            await DbContext.ResourceDeployments.CountDocumentsAsync(item => item.ResourceId == created.WebServiceId));
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<HostnameBinding>("HostnameBindings")
                .CountDocumentsAsync(binding => binding.ResourceId == created.WebServiceId));
        Assert.Equal(
            0,
            await DbContext.ResourceRegistrations.CountDocumentsAsync(item => item.ResourceId == created.WebServiceId));
        Assert.Equal(1L, await DbContext.CountAllOutboxMessagesAsync("pole.web-services/v1/web-service-deleted"));
        var deletionMessage = await DbContext.OutboxMessages
            .Find(message => message.EventType == "pole.web-services/v1/web-service-deleted")
            .SingleAsync();
        var deletionEvent = JsonSerializer.Deserialize<WebServiceDeletedEvent>(
            deletionMessage.PayloadJson,
            EventExtensions.SerializerOptions);
        Assert.NotNull(deletionEvent);
        Assert.Equal(2, deletionEvent.ResourceRevision);
    }

    private async Task<string> AddTargetAsync(bool publicIngress = true)
    {
        var id = ObjectId.GenerateNewId().ToString();
        var targets = Services.GetRequiredService<TestDeploymentTargetLookup>();
        if (publicIngress)
            targets.AddEligibleTarget(id, "apps.second.test.local");
        else
            targets.AddIneligiblePublicIngressTarget(id, "apps.private-only.test.local");
        await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .ReplaceOneAsync(
                profile => profile.Id == TestData.DefaultComputeProfileId,
                TestData.SeedComputeProfile(deploymentTargetIds: [TestData.DefaultDeploymentTargetId, id]));
        return id;
    }

    private CreateWebServiceRequest CreateOn(string groupId, string name, string targetId, int replicas)
    {
        var request = Data.CreateWebServiceRequest(groupId, name);
        return request with
        {
            Body = request.Body with
            {
                Placement = new WebServicePlacementRequest(DeploymentTargetId: targetId),
                Replicas = replicas,
            },
        };
    }
}
