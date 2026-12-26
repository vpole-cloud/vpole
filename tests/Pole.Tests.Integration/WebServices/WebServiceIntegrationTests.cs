// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Domains.Domain;
using Pole.Features.Events.Abstractions;
using Pole.Features.ResourceDeployments.Application.Endpoints;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Deployments;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Endpoints.Hostnames;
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
    /// <summary>A command that names its service reads the authorized ID of the actor of the scope.</summary>
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.GetRequiredService<ActorContext>()
            .Establish(new UserActor(Data.User.UserId, Data.User.Email, IsPlatformAdministrator: false));
    }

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
        Assert.Null(created.Placement.Ingress);

        var updated = (await Mediator.Send(
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(
                    TestData.ValidWebServiceSpec(),
                    [],
                    WebServiceExposureMode.Public,
                    Replicas: 2),
                Data.TenantId,
                Data.User))).AssertSuccess();

        var service = await Fixture.Database.WebServices().Find(item => item.Id == created.WebServiceId).SingleAsync();
        var deployment = updated.Placement;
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
                new UpdateWebServiceRequestBody(
                    TestData.ValidWebServiceSpec(),
                    [],
                    WebServiceExposureMode.Private,
                    Replicas: 2),
                Data.TenantId,
                Data.User))).AssertSuccess();
        var deployment = privateUpdate.Placement;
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
                Succeeded: true,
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
                new UpdateWebServiceRequestBody(
                    TestData.ValidWebServiceSpec(),
                    [],
                    WebServiceExposureMode.Private,
                    Replicas: 2),
                Data.TenantId,
                Data.User))).AssertSuccess();
        var stalePrivateDeployment = privateUpdate.Placement;
        var publicUpdate = (await Mediator.Send(
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(
                    TestData.ValidWebServiceSpec(),
                    [],
                    WebServiceExposureMode.Public,
                    Replicas: 2),
                Data.TenantId,
                Data.User))).AssertSuccess();
        var publicDeployment = publicUpdate.Placement;

        var completion = await Services.GetRequiredService<CompleteWebServiceDeployment>()(
            Data.TenantId,
            created.WebServiceId,
            new WebServiceDeploymentCompletion(
                stalePrivateDeployment.DeploymentId,
                group.Id,
                privateUpdate.ResourceRevision,
                stalePrivateDeployment.DesiredGeneration,
                Succeeded: true,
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
                new UpdateWebServiceRequestBody(spec, [], WebServiceExposureMode.Public, Replicas: 3),
                Data.TenantId,
                Data.User))).AssertSuccess();

        var placement = updated.Placement;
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
            release => Assert.Equal(placement.DeploymentId, release.Deployment.ResourceDeploymentId));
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

        var placement = created.Placement;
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

        var result = await Mediator.Send(
            new AddWebServiceHostnameRequest(
                template.Body.Name,
                new AddWebServiceHostnameBody(ObjectId.GenerateNewId().ToString(), "custom", "custom-hostname"),
                Data.TenantId,
                Data.User));
        var outcome = result.AssertSuccess();

        var error = Assert.IsType<WebServiceHostnameError>(outcome.Value);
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
        Assert.Empty(await DbContext.ResourceDeployments.Find(item => item.TenantId == Data.TenantId).ToListAsync());
        Assert.Empty(
            await Fixture.Database.WebServiceReleases().Find(item => item.TenantId == Data.TenantId).ToListAsync());
    }

    [Fact]
    public async Task Update_ChangesSpecReplicasAndComputeInOneRevisionAndRelease()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
        var profileId = ObjectId.GenerateNewId().ToString();
        await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .InsertOneAsync(TestData.SeedComputeProfile(id: profileId, isDefault: false));
        var spec = TestData.ValidWebServiceSpec() with
        {
            Image = new ImageInfoDto("docker.io", "nginx", "1.28"),
        };

        var result = await Mediator.Send(
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(
                    spec,
                    ["stable"],
                    WebServiceExposureMode.Public,
                    Replicas: 5,
                    ComputeProfileId: profileId),
                Data.TenantId,
                Data.User));
        var updated = result.AssertSuccess();
        Assert.Equal(2, updated.ResourceRevision);
        Assert.Equal(2, updated.Placement.ResourceRevision);
        Assert.Equal(created.Placement.DesiredGeneration + 1, updated.Placement.DesiredGeneration);
        Assert.Equal(5, updated.Placement.FixedReplicas);
        Assert.Equal(profileId, updated.Placement.Compute.Profile.ComputeProfileId);
        var release = await Fixture.Database
            .WebServiceReleases()
            .Find(item => item.WebServiceId == created.WebServiceId && item.ResourceRevision == 2)
            .SingleAsync();
        Assert.Equal(WebServiceReleaseAction.Update, release.Action);
        Assert.Equal(created.Placement.DeploymentId, release.Deployment.ResourceDeploymentId);
        Assert.Equal(
            2,
            await Fixture.Database
                .WebServiceReleases()
                .CountDocumentsAsync(item => item.WebServiceId == created.WebServiceId));
    }

    [Fact]
    public async Task Retry_CompletesThePendingReleaseWithoutAddingOne()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
        var failed = await FailAsync(created.Placement.DeploymentId, ResourceDeploymentOperation.Apply);

        var retried = Assert.IsType<ResourceDeploymentDto>((await RetryAsync(failed, "Apply")).Value);

        Assert.Equal(failed.DesiredGeneration, retried.Placement.DesiredGeneration);
        (await Services.GetRequiredService<CompleteWebServiceDeployment>()(
            Data.TenantId,
            created.WebServiceId,
            new WebServiceDeploymentCompletion(
                failed.Id,
                group.Id,
                failed.ResourceRevision,
                failed.DesiredGeneration,
                Succeeded: true,
                DateTime.UtcNow,
                null,
                null,
                EventCore.Create(Data.TenantId)))).AssertSuccess();
        var release = await Fixture.Database
            .WebServiceReleases()
            .Find(item => item.WebServiceId == created.WebServiceId)
            .SingleAsync();
        Assert.Equal(WebServiceReleaseAction.Create, release.Action);
        Assert.Equal(WebServiceReleaseOutcome.Succeeded, release.Outcome);
        Assert.Equal(
            "pole/resource-deployment.retried",
            (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, created.WebServiceId)).Last().ActionId);
    }

    [Theory]
    [InlineData(true, WebServiceReleaseOutcome.Pending, WebServiceReleaseOutcome.Succeeded)]
    [InlineData(false, WebServiceReleaseOutcome.Failed, WebServiceReleaseOutcome.Failed)]
    public async Task Update_OfTagsOnAFailedDeployment_FailsTheNewReleaseOnlyWhenNoRetryIsPossible(
        bool retryable,
        WebServiceReleaseOutcome recorded,
        WebServiceReleaseOutcome afterCompletion)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
        await FailAsync(created.Placement.DeploymentId, ResourceDeploymentOperation.Apply, retryable);

        var updated = (await Mediator.Send(
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(
                    TestData.ValidWebServiceSpec(),
                    ["changed"],
                    WebServiceExposureMode.Public,
                    Replicas: 2),
                Data.TenantId,
                Data.User))).AssertSuccess();

        Assert.Equal(created.Placement.DesiredGeneration, updated.Placement.DesiredGeneration);
        var release = await LoadReleaseAsync();
        Assert.Equal(recorded, release.Outcome);
        Assert.Equal(retryable ? null : "Transient", release.Deployment.FailureCode);

        (await Services.GetRequiredService<CompleteWebServiceDeployment>()(
            Data.TenantId,
            created.WebServiceId,
            new WebServiceDeploymentCompletion(
                updated.Placement.DeploymentId,
                group.Id,
                updated.Placement.ResourceRevision,
                updated.Placement.DesiredGeneration,
                Succeeded: true,
                DateTime.UtcNow,
                null,
                null,
                EventCore.Create(Data.TenantId)))).AssertSuccess();
        Assert.Equal(afterCompletion, (await LoadReleaseAsync()).Outcome);

        Task<WebServiceRelease> LoadReleaseAsync() => Fixture.Database
            .WebServiceReleases()
            .Find(item =>
                item.WebServiceId == created.WebServiceId && item.ResourceRevision == updated.ResourceRevision)
            .SingleAsync();
    }

    [Fact]
    public async Task Retry_RepeatsAFailedDeletion()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
        (await Mediator.Send(new DeleteWebServiceRequest(created.WebServiceId, Data.TenantId, Data.User)))
            .AssertSuccess();
        var failed = await FailAsync(created.Placement.DeploymentId, ResourceDeploymentOperation.Delete);

        Assert.IsType<ResourceDeploymentDto>((await RetryAsync(failed, "Delete")).Value);

        var retried = await DbContext.ResourceDeployments.Find(item => item.Id == failed.Id).SingleAsync();
        Assert.Equal(
            ResourceDeploymentOperation.Delete,
            Assert.IsType<PendingResourceDeploymentState>(retried.State).Operation);
        Assert.IsType<DeletingWebServiceLifecycle>(
            (await Fixture.Database.WebServices().Find(item => item.Id == created.WebServiceId).SingleAsync())
            .Lifecycle);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(TestData.DefaultComputeProfileId)]
    public async Task Update_KeepsComputeValuesWhenTheProfileInUseIsDisabled(string? computeProfileId)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
        var initial = created.Placement;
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
            new UpdateWebServiceRequest(
                created.WebServiceId,
                new UpdateWebServiceRequestBody(
                    TestData.ValidWebServiceSpec(),
                    [],
                    WebServiceExposureMode.Public,
                    initial.FixedReplicas + 1,
                    computeProfileId),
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
        var deploymentId = created.Placement.DeploymentId;

        (await Mediator.Send(new DeleteWebServiceRequest(created.WebServiceId, Data.TenantId, Data.User)))
            .AssertSuccess();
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

    private async Task<ResourceDeployment> FailAsync(
        string deploymentId,
        ResourceDeploymentOperation operation,
        bool retryable = true)
    {
        var deployment = await DbContext.ResourceDeployments.Find(item => item.Id == deploymentId).SingleAsync();
        var startedAtUtc = deployment.UpdatedAtUtc;
        var claimId = ObjectId.GenerateNewId().ToString();
        var claimable = operation is ResourceDeploymentOperation.Apply
            ? deployment.MarkRuntimeCellReady(startedAtUtc)
            : deployment;
        var failed = claimable
            .Start(deployment.DesiredGeneration, operation, claimId, startedAtUtc, startedAtUtc.AddMinutes(1))
            .Fail(
                deployment.DesiredGeneration,
                operation,
                claimId,
                "Transient",
                "Retry this deployment.",
                retryable,
                startedAtUtc,
                startedAtUtc);
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deploymentId, failed);
        return failed;
    }

    private async Task<RetryResourceDeploymentOutcome> RetryAsync(ResourceDeployment failed, string operation) =>
        (await Mediator.Send(
            new RetryResourceDeploymentRequest(failed.Id, Data.TenantId, Data.User, failed.Revision, operation)))
        .AssertHandlerOutcome();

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

    private CreateWebServiceRequest CreateOn(
        string groupId,
        string name,
        string targetId,
        int replicas)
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
