// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitProviders.Application;
using Pole.Features.GitProviders.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceDeployments.Events;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.SourceBuilds.Application.Common;
using Pole.Features.SourceBuilds.Application.Configurations;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.SourceBuilds.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Consumers;
using Pole.Features.WebServices.Application.Deployments;
using Pole.Features.WebServices.Application.Releases;
using Pole.Features.WebServices.Application.SourceDelivery;
using Pole.Features.WebServices.Domain;
using Pole.Features.WebServices.Events;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

[Collection(IntegrationTestCollection.Tenant1)]
public sealed class WebServiceSourceBuildDeploymentTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const string Digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private const string CompletedEvent = "pole.web-services/v1/web-service-deployment-completed";
    private const string SupersededEvent = "pole.web-services/v1/web-service-release-superseded";

    private readonly string ConfigurationId = ObjectId.GenerateNewId().ToString();
    private readonly string JobId = ObjectId.GenerateNewId().ToString();
    private readonly string RepositoryId = ObjectId.GenerateNewId().ToString();
    private readonly string WorkerId = ObjectId.GenerateNewId().ToString();

    protected override void ConfigureServices(IServiceCollection services) =>
        services.AddGitProvidersFeature(new ConfigurationBuilder().Build());

    [Fact]
    public async Task SourceBuildDeployment_CreatesTypedProvenanceAndCompletionEvent()
    {
        var webService = await SeedWebServiceAsync();
        var placement = CreatePlacement("507f1f77bcf86cd799439051", "507f1f77bcf86cd799439061");
        var mutationWriter = new SuccessfulSetMutationWriter([placement]);
        var service = CreateService([placement], mutationWriter.RequestSetApplyAsync);
        var request = CreateRequest(webService.Id);

        var result = await service.DeployAsync(request);

        var deployment = Assert.IsType<SourceBuildDeploymentResult>(result.Value);
        var updated = await Fixture.Database.WebServices().Find(item => item.Id == webService.Id).SingleAsync();
        Assert.Equal("harbor.test", updated.Spec.Image.ResolvedImage!.Server);
        Assert.Equal("pole-registry-project-1", updated.Spec.Image.ResolvedImage!.SecretName);
        var release = await Fixture.Database
            .WebServiceReleases()
            .Find(item => item.Id == deployment.ReleaseId)
            .SingleAsync();
        Assert.Equal(WebServiceReleaseAction.SourceBuild, release.Action);
        var provenance = Assert.IsType<SourceBuildReleaseProvenance>(release.Provenance);
        Assert.Equal(request.BuildJobId, provenance.BuildJobId);
        Assert.Equal(provenance.BuildJobId, release.ToDto().Provenance!.BuildJobId);
        Assert.Equal(provenance.SourceRepositoryId, release.ToDto().Provenance!.SourceRepositoryId);
        Assert.Equal(request.Image.Digest, provenance.ImageDigest);
        Assert.Equal(placement.DeploymentId, release.Deployment.ResourceDeploymentId);

        // A replayed promotion returns the stored release and records nothing new.
        Assert.IsType<SourceBuildDeploymentResult>((await service.DeployAsync(request)).Value);
        var audit = Assert.Single(await Fixture.Database.AuditRecordsForAsync(Data.TenantId, webService.Id));
        Assert.Equal("pole/web-service.source-build-promoted", audit.ActionId);
        Assert.Equal(
            new AutomationAuditActorRecord(
                "pole/source-build-configuration",
                ConfigurationId,
                JobId,
                new UserAuditActorRecord(Data.UserId, Data.UserEmail)),
            audit.Actor);
        Assert.Equal("build-1", Assert.Single(audit.Changes).Values!.After);

        Assert.Equal(1, mutationWriter.ApplyCallCount);
        Assert.Equal(updated.ActiveRevision, mutationWriter.LastCommand?.ResourceRevision);
        Assert.Equal(
            placement.DeploymentId,
            Assert.Single(mutationWriter.LastCommand!.Deployments).ResourceDeploymentId);
        var releaseDeployment = release.Deployment;
        var applied = new ResourceDeploymentAppliedEvent(
            releaseDeployment.ResourceDeploymentId,
            WebServiceResourceDeployment.ResourceType.Value,
            updated.Id,
            "507f1f77bcf86cd799439071",
            releaseDeployment.DeploymentGeneration,
            releaseDeployment.ResourceRevision)
        {
            EventCore = EventCore.Create(Data.TenantId),
        };
        var consumer = new WebServiceDeploymentConsumer(
            Services.GetRequiredService<CompleteWebServiceDeployment>(),
            TimeProvider.System);
        await consumer.Handle(applied);

        var completedRelease
            = await Fixture.Database.WebServiceReleases().Find(item => item.Id == release.Id).SingleAsync();
        Assert.Equal(WebServiceReleaseOutcome.Succeeded, completedRelease.Outcome);
        Assert.True(
            await Fixture.DbContext
                .OutboxMessages
                .Find(item =>
                    item.TenantId == Data.TenantId &&
                    item.EventType == "pole.web-services/v1/web-service-deployment-completed")
                .AnyAsync());
    }

    [Fact]
    public async Task SourceBuildDeployment_AbortsOnTypedResourceDeploymentRejection()
    {
        var webService = await SeedWebServiceAsync();
        var deployment = CreatePlacement("507f1f77bcf86cd799439051", "507f1f77bcf86cd799439061");
        var service = CreateService(
            [deployment],
            new RejectedSetMutationWriter(
                    new ResourceDeploymentPlacementUnavailable(webService.Id, deployment.DeploymentId))
                .RequestSetApplyAsync);

        var result = await service.DeployAsync(CreateRequest(webService.Id));

        var error = Assert.IsType<SourceBuildWebServiceDeploymentError>(result.Value);
        var rejected = Assert.IsType<SourceBuildWebServiceDeploymentRejected>(error.Value);
        var unavailable = Assert.IsType<SourceBuildResourceDeploymentPlacementUnavailable>(rejected.Reason.Value);
        Assert.Equal(deployment.DeploymentId, unavailable.ResourceDeploymentId);

        var persisted = await Fixture.Database.WebServices().Find(item => item.Id == webService.Id).SingleAsync();
        Assert.Equal(webService.Spec.Image, persisted.Spec.Image);
        Assert.Equal(webService.ActiveRevision, persisted.ActiveRevision);
        Assert.False(
            await Fixture.Database.WebServiceReleases().Find(item => item.WebServiceId == webService.Id).AnyAsync());
        Assert.False(
            await Fixture.DbContext
                .OutboxMessages
                .Find(item =>
                    item.TenantId == Data.TenantId && item.EventType == "pole.web-services/v1/web-service-updated")
                .AnyAsync());
    }

    [Fact]
    public async Task SourceBuildDeployment_DoesNotReapplyADeploymentThatIsBeingDeleted()
    {
        var webService = await SeedWebServiceAsync();
        var deleting = CreatePlacement("507f1f77bcf86cd799439051", "507f1f77bcf86cd799439061") with
        {
            DesiredOperation = ResourceDeploymentDesiredOperation.Delete,
            Status = ResourceDeploymentStatus.Pending,
        };
        var writer = new SuccessfulSetMutationWriter([deleting]);
        var service = CreateService([deleting], writer.RequestSetApplyAsync);

        var result = await service.DeployAsync(CreateRequest(webService.Id));

        var error = Assert.IsType<SourceBuildWebServiceDeploymentError>(result.Value);
        Assert.IsType<SourceBuildWebServiceHasNoActiveDeployments>(error.Value);
        Assert.Equal(0, writer.ApplyCallCount);
        Assert.False(
            await Fixture.Database.WebServiceReleases().Find(item => item.WebServiceId == webService.Id).AnyAsync());
    }

    [Fact]
    public async Task SourceBuildDeployment_EndsTheBuildJobWhenAnotherReleaseReplacesItsPendingOne()
    {
        var webService = await SeedWebServiceAsync();
        var placement = CreatePlacement("507f1f77bcf86cd799439051", "507f1f77bcf86cd799439061");
        var service = CreateService([placement], new SuccessfulSetMutationWriter([placement]).RequestSetApplyAsync);
        var promoted = Assert.IsType<SourceBuildDeploymentResult>(
            (await service.DeployAsync(CreateRequest(webService.Id))).Value);
        var pending = await LoadReleaseAsync(promoted.ReleaseId);
        Assert.Equal(WebServiceReleaseOutcome.Pending, pending.Outcome);
        Assert.Equal(
            promoted.ReleaseId,
            Assert.IsType<DeployingSourceBuild>((await LoadJobAsync(JobId)).State).ReleaseId);
        Assert.IsType<SourceBuildWebServiceHasActiveJobs>((await CheckDeletionAsync(webService.Id)).Value);
        Assert.IsType<SourceBuildConfigurationHasActiveJobs>((await DeleteConfigurationAsync()).Value);

        // A configuration change records its own release while the build's release is still pending.
        var next = pending with
        {
            Id = ObjectId.GenerateNewId().ToString(),
            ResourceRevision = pending.ResourceRevision + 1,
            Deployment = pending.Deployment with
            {
                ResourceRevision = pending.Deployment.ResourceRevision + 1,
                DeploymentGeneration = pending.Deployment.DeploymentGeneration + 1,
            },
        };
        await DbContext.RunOutcomeInTransactionAsync<string>(async (transaction, cancellationToken) =>
        {
            await Services.GetRequiredService<PersistCurrentWebServiceRelease>()(
                transaction.Session,
                next,
                cancellationToken);
            return transaction.Commit(next.Id);
        });

        var superseded = Assert.Single(await LoadEventsAsync<WebServiceReleaseSupersededEvent>(SupersededEvent));
        Assert.Equal(pending.Id, superseded.ReleaseId);
        Assert.Equal(webService.Id, superseded.WebServiceId);
        Assert.Equal(next.Id, superseded.SupersededByReleaseId);
        Assert.Equal(Data.TenantId, superseded.EventCore.TenantId);
        var sourceBuilds = CreateSourceBuildConsumer();
        await sourceBuilds.HandleAsync(superseded);

        var ended = await LoadJobAsync(JobId);
        var failed = Assert.IsType<FailedSourceBuild>(ended.State);
        Assert.Equal(SourceBuildPhase.Deploying, failed.Phase);
        Assert.Equal("ReleaseSuperseded", failed.Code);
        Assert.Contains("newer change", failed.Message, StringComparison.Ordinal);

        // The newer release completes as usual, and neither its completion nor a repeated event changes the job.
        await ApplyDeploymentAsync(next);
        Assert.Equal(WebServiceReleaseOutcome.Superseded, (await LoadReleaseAsync(pending.Id)).Outcome);
        Assert.Equal(WebServiceReleaseOutcome.Succeeded, (await LoadReleaseAsync(next.Id)).Outcome);
        var completed = Assert.Single(await LoadEventsAsync<WebServiceDeploymentCompletedEvent>(CompletedEvent));
        Assert.Equal(next.Id, completed.ReleaseId);
        await sourceBuilds.HandleAsync(completed);
        await sourceBuilds.HandleAsync(superseded);
        Assert.Equal(ended, await LoadJobAsync(JobId));

        Assert.IsType<NoActiveSourceBuilds>((await CheckDeletionAsync(webService.Id)).Value);
        // Only the service that still uses the configuration keeps it, not the ended job.
        Assert.IsType<SourceBuildConfigurationInUse>((await DeleteConfigurationAsync()).Value);
    }

    [Fact]
    public async Task SourceBuildDeployment_EndsTheFirstOfTwoBuildsAndCompletesTheSecond()
    {
        var webService = await SeedWebServiceAsync();
        var placement = CreatePlacement("507f1f77bcf86cd799439051", "507f1f77bcf86cd799439061");
        var service = CreateService([placement], new SuccessfulSetMutationWriter([placement]).RequestSetApplyAsync);
        var first = Assert.IsType<SourceBuildDeploymentResult>(
            (await service.DeployAsync(CreateRequest(webService.Id))).Value);
        var secondJobId = await SeedNextBuildAsync();

        var request = CreateRequest(webService.Id);
        var second = Assert.IsType<SourceBuildDeploymentResult>(
            (await service.DeployAsync(
                request with
                {
                    BuildJobId = secondJobId,
                    Authority = request.Authority with { Generation = 2 },
                })).Value);

        var superseded = Assert.Single(await LoadEventsAsync<WebServiceReleaseSupersededEvent>(SupersededEvent));
        Assert.Equal((first.ReleaseId, second.ReleaseId), (superseded.ReleaseId, superseded.SupersededByReleaseId));
        await ApplyDeploymentAsync(await LoadReleaseAsync(second.ReleaseId));
        var completed = Assert.Single(await LoadEventsAsync<WebServiceDeploymentCompletedEvent>(CompletedEvent));
        // The two events are independent, so the newer build may end first.
        var sourceBuilds = CreateSourceBuildConsumer();
        await sourceBuilds.HandleAsync(completed);
        Assert.IsType<DeployingSourceBuild>((await LoadJobAsync(JobId)).State);
        await sourceBuilds.HandleAsync(superseded);

        Assert.Equal("ReleaseSuperseded", Assert.IsType<FailedSourceBuild>((await LoadJobAsync(JobId)).State).Code);
        Assert.Equal(
            second.ReleaseId,
            Assert.IsType<SucceededSourceBuild>((await LoadJobAsync(secondJobId)).State).ReleaseId);
        Assert.IsType<NoActiveSourceBuilds>((await CheckDeletionAsync(webService.Id)).Value);
    }

    /// <summary>
    ///     A deployment that fails again and again keeps its build open, so the next build is the way out of it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceBuildDeployment_ReplacesADeploymentThatKeepsRetrying(bool duringAnAttempt)
    {
        var webService = await SeedWebServiceAsync();
        var placement = await SeedPlacementAsync(webService);
        var service = CreateStoredPlacementService();
        var first = Assert.IsType<SourceBuildDeploymentResult>(
            (await service.DeployAsync(CreateRequest(webService.Id))).Value);
        await RunAttemptsAsync(placement.Id, count: 3, duringAnAttempt);
        Assert.IsType<DeployingSourceBuild>((await LoadJobAsync(JobId)).State);
        var secondJobId = await SeedNextBuildAsync();

        var request = CreateRequest(webService.Id);
        var second = Assert.IsType<SourceBuildDeploymentResult>(
            (await service.DeployAsync(
                request with
                {
                    BuildJobId = secondJobId,
                    Authority = request.Authority with { Generation = 2 },
                })).Value);

        var replaced = await LoadPlacementAsync(placement.Id);
        // An attempt that runs is not cut off: the new release starts when it ends.
        if (duringAnAttempt)
            replaced = FailAttempt(replaced);
        Assert.Equal(0, Assert.IsType<PendingResourceDeploymentState>(replaced.State).AttemptCount);
        var release = await LoadReleaseAsync(second.ReleaseId);
        Assert.Equal(
            (release.Deployment.DeploymentGeneration, release.Deployment.ResourceRevision),
            (replaced.DesiredGeneration, replaced.ResourceRevision));
        var superseded = Assert.Single(await LoadEventsAsync<WebServiceReleaseSupersededEvent>(SupersededEvent));
        Assert.Equal((first.ReleaseId, second.ReleaseId), (superseded.ReleaseId, superseded.SupersededByReleaseId));
        await CreateSourceBuildConsumer().HandleAsync(superseded);
        Assert.Equal("ReleaseSuperseded", Assert.IsType<FailedSourceBuild>((await LoadJobAsync(JobId)).State).Code);
    }

    private Task<SourceBuildJob> LoadJobAsync(string jobId) =>
        DbContext.SourceBuildJobs.Find(item => item.Id == jobId).SingleAsync();

    private Task<WebServiceRelease> LoadReleaseAsync(string releaseId) =>
        Fixture.Database.WebServiceReleases().Find(item => item.Id == releaseId).SingleAsync();

    private async Task<IReadOnlyList<TEvent>> LoadEventsAsync<TEvent>(string eventType) =>
        (await Fixture.DbContext
            .OutboxMessages
            .Find(item => item.TenantId == Data.TenantId && item.EventType == eventType)
            .ToListAsync()).Select(item =>
            JsonSerializer.Deserialize<TEvent>(item.PayloadJson, EventExtensions.SerializerOptions)!)
        .ToArray();

    private CompleteSourceBuildOnDeploymentConsumer CreateSourceBuildConsumer() => new(
        Services.GetRequiredService<CompleteSourceBuildJobOnDeployment>(),
        TimeProvider.System);

    private Task ApplyDeploymentAsync(WebServiceRelease release) =>
        new WebServiceDeploymentConsumer(
            Services.GetRequiredService<CompleteWebServiceDeployment>(),
            TimeProvider.System).Handle(
            new ResourceDeploymentAppliedEvent(
                release.Deployment.ResourceDeploymentId,
                WebServiceResourceDeployment.ResourceType.Value,
                release.WebServiceId,
                "507f1f77bcf86cd799439071",
                release.Deployment.DeploymentGeneration,
                release.Deployment.ResourceRevision)
            {
                EventCore = EventCore.Create(Data.TenantId),
            });

    private Task<EnsureNoWebServiceActiveSourceBuildsOutcome> CheckDeletionAsync(string webServiceId) =>
        DbContext.RunOutcomeInTransactionAsync<EnsureNoWebServiceActiveSourceBuildsOutcome>(async (
            transaction, cancellationToken) => transaction.Commit(
            await Services.GetRequiredService<EnsureNoWebServiceActiveSourceBuilds>()(
                new EnsureNoWebServiceActiveSourceBuildsRequest(Data.TenantId, webServiceId),
                transaction.Session,
                cancellationToken)));

    private Task<PersistDeletedSourceBuildConfigurationOutcome> DeleteConfigurationAsync() =>
        Services.GetRequiredService<DeleteSourceBuildConfiguration>()(
            Data.TenantId,
            ConfigurationId,
            TestAuditActors.User);

    /// <summary>A second build of the same configuration that has pushed its image.</summary>
    private async Task<string> SeedNextBuildAsync()
    {
        await DbContext.SourceBuildConfigurations.UpdateOneAsync(
            item => item.Id == ConfigurationId,
            Builders<SourceBuildConfiguration>.Update.Set(item => item.BuildGeneration, 2));
        var now = DateTime.UtcNow;
        var job = await LoadJobAsync(JobId) with
        {
            Id = ObjectId.GenerateNewId().ToString(),
            InputVersion = new SourceBuildInputVersion(1, 1, 2),
            PromotionFence = 0,
            State = new PushingSourceBuild(
                now,
                SourceBuildArtifactFactory.Create("harbor.test/pole-test/web-services/service-1:build-1", Digest)),
            UpdatedAtUtc = now,
        };
        await DbContext.SourceBuildJobs.InsertOneAsync(job);
        return job.Id;
    }

    private async Task<WebService> SeedWebServiceAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var allocated = Data.SeedWebService(group.Id);
        allocated = allocated with
        {
            IsolationScopeId = group.DefaultIsolationScopeId,
            Spec = allocated.Spec with { Image = new UnboundSourceBuildImage() },
            Lifecycle = new PreparedWebServiceLifecycle(),
            Exposure = WebServiceExposure.Create(WebServiceExposureMode.Public),
        };
        var webService = allocated.AcceptConfigurationAwaitingArtifact(
            allocated.Spec with { Image = WebServiceImageFactory.Pending(ConfigurationId) },
            allocated.Tags,
            allocated.Exposure);
        var connection = GitProviderConnectionFactory.Create(
            Data.TenantId,
            "build-github",
            GitProviderKind.GitHub,
            "installation-" + Data.TenantId,
            "account",
            "owner",
            GitProviderAccountType.User,
            GitProviderRepositorySelection.All,
            Data.UserId,
            GitProviderConnectionFactory.DefaultOptions);
        await DbContext.GitProviderConnections.InsertOneAsync(connection);
        var now = DateTime.UtcNow;
        await DbContext.SourceRepositories.InsertOneAsync(
            SourceRepositoryFactory.Create(
                Data.TenantId,
                "application",
                connection.Id,
                "application",
                "owner/application",
                "https://github.test/owner/application",
                true,
                "main",
                new SourceRepositoryFactory.CreateOptions(RepositoryId, now, now)));
        var configuration = SourceBuildConfigurationFactory.Create(
                Data.TenantId,
                "resource-group",
                "application-build",
                RepositoryId,
                webService.Id,
                new SourceBuildRecipe("FROM scratch"),
                new ManualSourceBuildConfigurationOrigin(Data.UserId),
                new SourceBuildConfigurationFactory.CreateOptions(ConfigurationId, now)) with
            {
                BuildGeneration = 1,
            };
        await DbContext.SourceBuildConfigurations.InsertOneAsync(configuration);
        var job = SourceBuildJobFactory.CreateManual(
                Data.TenantId,
                "resource-group",
                ConfigurationId,
                RepositoryId,
                webService.Id,
                "main",
                new string('a', 40),
                new SourceBuildInputVersion(1, 1, 1),
                configuration.Recipe,
                Data.UserId,
                Data.UserEmail,
                new SourceBuildJobFactory.CreateOptions(JobId, now)) with
            {
                Execution = new ClaimedSourceBuildExecution("deployment-test", 1, now.AddMinutes(2)),
            };
        job = job.StartCloning(now)
            .StartAnalyzing(now)
            .StartBuilding(now)
            .StartPushing(
                SourceBuildArtifactFactory.Create("harbor.test/pole-test/web-services/service-1:build-1", Digest),
                now);
        await DbContext.SourceBuildJobs.InsertOneAsync(job);
        await DbContext.RunOutcomeInTransactionAsync<RegisteredResource>(async (transaction, cancellationToken) =>
        {
            var registration = await Services.GetRequiredService<IResourceRegistrar>()
                .RegisterAsync(
                    new RegisterResourceRequest(
                        TenantId: webService.TenantId,
                        ResourceGroupId: group.Id,
                        Resource: new ResourceRegistrationDescriptor(
                            WebServiceResourceDeployment.ResourceType,
                            webService.Id,
                            webService.Name)),
                    session: transaction.Session,
                    cancellationToken: cancellationToken);
            var registered = Assert.IsType<RegisteredResource>(registration.Value);
            await Fixture.Database
                .WebServices()
                .InsertOneAsync(transaction.Session, webService, cancellationToken: cancellationToken);
            return transaction.Commit(registered);
        });
        return webService;
    }

    /// <summary>The service with the stored placement, as the server composes it.</summary>
    private WebServiceSourceBuildDeploymentService CreateStoredPlacementService() => CreateService(
        Services.GetRequiredService<LoadResourceDeploymentPlanningSnapshot>(),
        Services.GetRequiredService<RequestResourceDeploymentSetApply>());

    private async Task<ResourceDeployment> SeedPlacementAsync(WebService webService)
    {
        var createdAtUtc = DateTime.UtcNow;
        var runtimeCell = RuntimeCellFactory.Create(
                Data.TenantId,
                webService.ResourceGroupId,
                webService.IsolationScopeId,
                TestData.DefaultDeploymentTargetId,
                "retrying-deployment",
                new RuntimeCellFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), createdAtUtc))
            .MarkReady(expectedGeneration: 1, createdAtUtc);
        await DbContext.RuntimeCells.InsertOneAsync(runtimeCell);
        var placement = ResourceDeploymentFactory.Create(
            Data.TenantId,
            WebServiceResourceDeployment.ResourceType,
            webService.Id,
            webService.ResourceGroupId,
            webService.IsolationScopeId,
            ResolvedResourcePlacement.Create(
                runtimeCell.Id,
                TestData.DefaultDeploymentTargetId,
                runtimeCell.KubernetesNamespace,
                runtimeCellGeneration: 1,
                targetWorkloadConfigurationRevision: 1,
                ResolvedIngressConfiguration.Create("traefik", "letsencrypt-prod"),
                storage: null,
                ResourceDeploymentTestData.Compute(),
                createdAtUtc),
            ResourcePlacementCapability.SingleTarget,
            runtimeCellReady: true,
            ResourceDeploymentFactory.DefaultOptions with
            {
                Id = ObjectId.GenerateNewId().ToString(),
                CreatedAtUtc = createdAtUtc,
            });
        await DbContext.ResourceDeployments.InsertOneAsync(placement);
        return placement;
    }

    private Task<ResourceDeployment> LoadPlacementAsync(string deploymentId) =>
        DbContext.ResourceDeployments.Find(item => item.Id == deploymentId).SingleAsync();

    /// <summary>Fails every attempt but the last, which still runs or has failed as well.</summary>
    private async Task RunAttemptsAsync(
        string deploymentId,
        int count,
        bool lastStillRuns)
    {
        var placement = await LoadPlacementAsync(deploymentId);
        for (var attempt = 1; attempt <= count; attempt++)
        {
            placement = placement.Start(
                placement.DesiredGeneration,
                placement.DesiredOperation,
                WorkerId,
                placement.UpdatedAtUtc,
                placement.UpdatedAtUtc.AddMinutes(5));
            if (attempt == count && lastStillRuns)
                break;
            placement = FailAttempt(placement);
            if (attempt < count)
                placement = placement.Retry(placement.UpdatedAtUtc);
        }

        await StorePlacementAsync(placement);
    }

    private ResourceDeployment FailAttempt(ResourceDeployment placement)
    {
        var running = Assert.IsType<ReconcilingResourceDeploymentState>(placement.State);
        return placement.Fail(
            running.Generation,
            running.Operation,
            WorkerId,
            "KubernetesUnavailable",
            "Kubernetes API is temporarily unavailable.",
            retryable: true,
            placement.UpdatedAtUtc,
            placement.UpdatedAtUtc.AddMinutes(1));
    }

    private Task StorePlacementAsync(ResourceDeployment placement) =>
        DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == placement.Id, placement);

    private WebServiceSourceBuildDeploymentService CreateService(
        IReadOnlyList<PlacementSummaryDto> deployments,
        RequestResourceDeploymentSetApply requestSetApply) => CreateService(
        new FixedSetQueryService(deployments).LoadAsync,
        requestSetApply);

    private WebServiceSourceBuildDeploymentService
        CreateService(
            LoadResourceDeploymentPlanningSnapshot loadPlacements,
            RequestResourceDeploymentSetApply requestSetApply) => new(
        Services.GetRequiredService<LoadWebServiceForSourceBuild>(),
        Services.GetRequiredService<RunMongoOutcomeTransaction<DeploySourceBuildWebServiceOutcome>>(),
        loadPlacements,
        requestSetApply,
        Services.GetRequiredService<PersistWebServiceArtifactPromotion>(),
        Services.GetRequiredService<BeginSourceBuildPromotion>(),
        Services.GetRequiredService<CompleteSourceBuildPromotion>(),
        Services.GetRequiredService<PersistCurrentWebServiceRelease>(),
        Services.GetRequiredService<AppendTenantAuditRecord>(),
        TimeProvider.System);

    private SourceBuildDeploymentRequest CreateRequest(string webServiceId) => new(
        Data.TenantId,
        webServiceId,
        JobId,
        RepositoryId,
        new string('a', 40),
        new SourceBuildDeploymentAuthority(ConfigurationId, 1, 1, "deployment-test", 1),
        Data.UserId,
        Data.UserEmail,
        new SourceBuildDeploymentImage(
            "harbor.test",
            "pole-test/web-services/service-1",
            "build-1",
            Digest,
            "pole-registry-project-1"));

    private static PlacementSummaryDto CreatePlacement(string deploymentId, string targetId) => new(
        deploymentId,
        "507f1f77bcf86cd799439070",
        ObjectId.GenerateNewId().ToString(),
        targetId,
        DesiredGeneration: 1,
        ObservedGeneration: 1,
        Status: ResourceDeploymentStatus.Applied,
        FailureCode: null,
        new ComputeConfigurationSummaryDto(
            new ComputeProfileReference(ObjectId.GenerateNewId().ToString()),
            "default",
            new ComputeResourceValuesDto(250, 256),
            new ComputeResourceValuesDto(1000, 512),
            ImmutableList<ComputeExtendedResourceDto>.Empty),
        Endpoints: [],
        ResourceRevision: 1,
        FixedReplicas: 2,
        Ingress: ResourceDeploymentIngressConfiguration.Create(
            "traefik",
            "letsencrypt-prod",
            "example.test",
            [$"{deploymentId}.example.test"]),
        DeploymentRevision: 1,
        DesiredOperation: ResourceDeploymentDesiredOperation.Apply,
        Isolation: new ResourceDeploymentIsolationDto(
            "Unknown",
            "EnforcementRequired",
            "EnforcementNotEstablished",
            null),
        FailedAttempts: 0,
        Retryable: false,
        RetryNotBeforeUtc: null);

    private sealed class SuccessfulSetMutationWriter(
        IReadOnlyList<PlacementSummaryDto> deployments
    )
    {
        public int ApplyCallCount { get; private set; }
        public ResourceDeploymentSetApplyRequest? LastCommand { get; private set; }

        public Task<ResourceDeploymentSetMutationOutcome> RequestSetApplyAsync(
            ResourceDeploymentSetApplyRequest command,
            IClientSessionHandle session,
            CancellationToken cancellationToken = default)
        {
            ApplyCallCount++;
            LastCommand = command;
            return Task.FromResult<ResourceDeploymentSetMutationOutcome>(
                new MutatedResourceDeployments(
                    deployments.Select(item => item with
                        {
                            DesiredGeneration = item.DesiredGeneration + 1,
                            ResourceRevision = command.ResourceRevision,
                            Status = ResourceDeploymentStatus.Pending,
                        })
                        .ToArray()));
        }
    }

    private sealed class RejectedSetMutationWriter(
        ResourceDeploymentMutationError error
    )
    {
        public Task<ResourceDeploymentSetMutationOutcome> RequestSetApplyAsync(
            ResourceDeploymentSetApplyRequest command,
            IClientSessionHandle session,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ResourceDeploymentSetMutationOutcome>(error);
    }

    private sealed class FixedSetQueryService(
        IReadOnlyList<PlacementSummaryDto> deployments
    )
    {
        public Task<LoadResourceDeploymentPlanningSnapshotOutcome> LoadAsync(
            ResourceDeploymentPlanningRequest request,
            IClientSessionHandle session,
            CancellationToken cancellationToken)
        {
            Assert.True(session.IsInTransaction);
            var items = deployments.Select(item => new ResourceDeploymentPlanningItem(
                    item.DeploymentId,
                    "group",
                    item.IsolationScopeId,
                    item.DeploymentTargetId,
                    item.DeploymentRevision,
                    item.FixedReplicas,
                    new ResourceDeploymentComputeConfiguration(
                        item.Compute.Profile.ComputeProfileId,
                        item.DeploymentTargetId,
                        item.Compute.DisplayName,
                        new ResourceDeploymentComputeResourceValues(
                            item.Compute.Requests.CpuMillis,
                            item.Compute.Requests.MemoryMi),
                        new ResourceDeploymentComputeResourceValues(
                            item.Compute.Limits.CpuMillis,
                            item.Compute.Limits.MemoryMi),
                        ComputeArchitecture.Any,
                        [],
                        [],
                        [],
                        [],
                        [],
                        null),
                    item.DesiredOperation == ResourceDeploymentDesiredOperation.Delete
                        ? ResourceDeploymentPlanningState.Deleting
                        : ResourceDeploymentPlanningState.Prepared,
                    null,
                    item.Ingress,
                    1,
                    item.DesiredGeneration,
                    item.ResourceRevision))
                .ToArray();
            return Task.FromResult<LoadResourceDeploymentPlanningSnapshotOutcome>(
                new ResourceDeploymentPlanningSnapshot(
                    request.TenantId,
                    request.ResourceType,
                    request.ResourceId,
                    items));
        }
    }
}
