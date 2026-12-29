// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.Domains.Application.DomainZones;
using Pole.Features.Domains.Application.Endpoints;
using Pole.Features.Domains.Domain;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Domain;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Domain;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Endpoints;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A cluster that takes nothing new still accepts a new commit for what already runs there, as REST does. What is
///     applied to Kubernetes, and when, stays the decision of the reconciler.
/// </summary>
[Collection(IntegrationTestCollection.Global)]
public sealed class ExistingResourcesDuringPauseTests(
    MongoReplicaSetFixture fixture
) : IsolatedDeclarativePipelineTestBase(fixture)
{
    private static readonly string[] Causes = ["turned off", "evidence missing", "disabled", "marked for deletion"];

    private IMongoCollection<DeploymentTarget> Targets =>
        Fixture.Database.GetCollection<DeploymentTarget>("DeploymentTargets");

    [Fact]
    public Task Redis() => AssertUpdatesPassAsync(
        change => Replace(RedisSnapshot(), "[production, cache]", $"[change-{change}]"),
        refusesCreation: true);

    [Fact]
    public Task SeaweedFS() => AssertUpdatesPassAsync(
        change => Replace(SeaweedFSSnapshot(), "[production, media]", $"[change-{change}]"),
        refusesCreation: true);

    [Fact]
    public Task Functions() => AssertUpdatesPassAsync(
        change => Replace(FunctionSnapshot(), "tag: one", $"tag: change-{change}"),
        refusesCreation: true,
        settle: async () => await FailFunctionRuntime(await CurrentFunction()));

    [Fact]
    public async Task Postgres()
    {
        await SeedPostgresPlanningCatalog();
        await AssertCreationRefusedAsync(PostgresSnapshot());
        await InitializePostgres();
        await AssertUpdatesPassAsync(change => PostgresSnapshot(size: 5 + change));
        await AssertRemovalWorksAsync(1);
    }

    [Fact]
    public async Task Web_services()
    {
        await EnablePublicWebTargetAsync();
        await AssertUpdatesPassAsync(change => WebSnapshot("Public", change), refusesCreation: true);
    }

    [Fact]
    public async Task A_private_web_service_becomes_public_only_after_the_pause()
    {
        await EnablePublicWebTargetAsync();
        await AssertAppliedAsync(WebSnapshot("Private", 0));
        foreach (var cause in Causes)
        {
            var target = await PauseAsync(cause);
            await AssertBlockedAsync(WebSnapshot("Public", 0), cause);
            Assert.Null((await PlacementAsync()).ResolvedPlacement.Ingress?.Hostnames.FirstOrDefault());
            await ResumeAsync(target);
        }

        await AssertAppliedAsync(WebSnapshot("Public", 0));
    }

    [Fact]
    public async Task Domain_zones_keep_working_and_new_ones_wait()
    {
        await EnablePublicWebTargetAsync();
        foreach (var cause in Causes)
        {
            var target = await PauseAsync(cause);
            await AssertBlockedAsync(DomainZoneSnapshot(), cause);
            Assert.Equal(0, await DomainZones.CountDocumentsAsync(_ => true));
            await ResumeAsync(target);
        }

        await AssertUpdatesPassAsync(_ => DomainZoneSnapshot());
    }

    [Fact]
    public async Task A_public_web_service_gets_a_hostname()
    {
        await EnablePublicWebTargetAsync();
        ManifestFile[] before = [.. WebSnapshot("Public", 0), .. DomainZoneSnapshot()];
        await AssertAppliedAsync(before);
        var number = 0;
        foreach (var cause in Causes)
        {
            var target = await PauseAsync(cause);
            before = [.. before, Hostname(number)];
            await AssertAppliedAsync(before, cause);
            Assert.Contains(
                $"api-{number}.company.{Data.Hostname("apps")}",
                (await PlacementAsync()).ResolvedPlacement.Ingress!.Hostnames);
            await ResumeAsync(target);
            number++;
        }
    }

    /// <summary>PostgreSQL has its removal in <see cref="Postgres" />.</summary>
    [Fact]
    public async Task Removal_works()
    {
        await ApplyEveryKindAsync();

        await AssertRemovalWorksAsync(3);

        Assert.IsType<DeletingSeaweedFSLifecycle>(
            (await Fixture.Database.SeaweedFSServices().Find(_ => true).SingleAsync()).Lifecycle);
        Assert.Equal(0, await DomainZones.CountDocumentsAsync(item => item.Domain.StartsWith("company.")));
    }

    /// <summary>The PostgreSQL feature tests cover its endpoints.</summary>
    [Fact]
    public async Task A_user_changes_and_deletes_every_kind()
    {
        await ApplyEveryKindAsync();

        ActAsUser();
        // Without the ownership of the source these are ordinary resources that a user manages.
        await Inventory.DeleteManyAsync(_ => true);
        Services.ActAs(Data.User);
        var change = 0;
        foreach (var cause in Causes)
        {
            var target = await PauseAsync(cause);
            await ChangeAsUserAsync(++change);
            await ResumeAsync(target);
        }

        await PauseAsync("turned off");
        await DeleteAsUserAsync();
    }

    private async Task ApplyEveryKindAsync()
    {
        await EnablePublicWebTargetAsync();
        await AddFunctionGatewayAsync();
        await AssertAppliedAsync(
        [
            .. RedisSnapshot(), .. SeaweedFSSnapshot(), .. FunctionSnapshot(),
            .. WebSnapshot("Public", 0), .. DomainZoneSnapshot(),
        ]);
    }

    private async Task AssertRemovalWorksAsync(int workloads)
    {
        await PauseAsync("turned off");

        await ConfirmRemovalAsync([], "remove-everything");

        // A deleted storage service keeps its workload until its retention period ends.
        var placements = await DbContext.ResourceDeployments
            .Find(item => item.ResourceType != "pole/seaweedfs")
            .ToListAsync();
        Assert.Equal(workloads, placements.Count);
        Assert.All(placements, item => Assert.Equal(ResourceDeploymentOperation.Delete, item.DesiredOperation));
    }

    /// <summary>The public target of the web tests has no source for the function gateway.</summary>
    private async Task AddFunctionGatewayAsync()
    {
        var target = await Targets.Find(item => item.Id == TestData.DefaultDeploymentTargetId).SingleAsync();
        var configuration = target.WorkloadConfiguration;
        await ResumeAsync(
            (target with
            {
                WorkloadConfiguration = DeploymentTargetWorkloadConfiguration.Create(
                    configuration.Ingress,
                    new DeploymentTargetNetworkSources(
                        configuration.NetworkSources.Entries.Add(
                            FunctionResourceDeployment.GatewaySourceName,
                            DeploymentTargetCidrNetworkSource.Create("192.0.2.9/32")))),
            }).AttestForTests());
    }

    private async Task ChangeAsUserAsync(int change)
    {
        ImmutableHashSet<string> tags = [$"change-{change}"];
        Assert.IsType<RedisSaved>(
            (await SendAsUserAsync(new UpdateRedisServiceRequest("cache", new(tags), Data.TenantId).ToCommand()))
            .Value);
        Assert.IsType<SeaweedFSSaved>(
            (await SendAsUserAsync(new UpdateSeaweedFSServiceRequest("media", new(tags), Data.TenantId).ToCommand()))
            .Value);
        var service = await Service();
        (await Mediator.Send(
            new UpdateWebServiceRequest(
                service.Id,
                new UpdateWebServiceRequestBody(
                    service.Spec.ToDto() with { Image = new ImageInfoDto("docker.io", "nginx", $"user-{change}") },
                    tags,
                    WebServiceExposureMode.Public,
                    Replicas: change + 1,
                    ExpectedRevision: service.ActiveRevision),
                Data.TenantId,
                Data.User))).AssertSuccess();
        var function = await CurrentFunction();
        await FailFunctionRuntime(function);
        Assert.IsType<UpdateFunctionAppResponse>(
            (await Mediator.Send(
                new UpdateFunctionAppRequest(
                    function.Id,
                    new UpdateFunctionAppRequestBody(FunctionRevision(change), tags),
                    Data.TenantId,
                    Data.User))).AssertHandlerOutcome()
            .Value);
    }

    private async Task DeleteAsUserAsync()
    {
        Assert.IsType<RedisSaved>((await SendAsUserAsync(new DeleteRedis(Data.TenantId, "cache"))).Value);
        Assert.IsType<SeaweedFSSaved>((await DeleteSeaweedFSAsync("media")).Value);
        (await Mediator.Send(new DeleteWebServiceRequest((await Service()).Id, Data.TenantId, Data.User)))
            .AssertSuccess();
        Assert.IsType<DeleteFunctionAppResponse>(
            (await Mediator.Send(new DeleteFunctionAppRequest((await CurrentFunction()).Id, Data.TenantId, Data.User)))
            .AssertHandlerOutcome()
            .Value);
        var zone = await DomainZones.Find(item => item.Domain.StartsWith("company.")).SingleAsync();
        Assert.IsType<ManagedDomainZoneDeleted>(
            (await Mediator.Send(new DeleteDomainZoneRequest(zone.Id, Data.TenantId, Data.User))).AssertHandlerOutcome()
            .Value);
    }

    private static FunctionRevisionRequest FunctionRevision(int change) => new(
        new FunctionImageRequest("registry.example", "team/functions", $"user-{change}"),
        new FunctionConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretReference>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
        [
            new FunctionHandlerRequest(
                "webhook",
                4,
                new HttpFunctionTriggerRequest("orders/{id}", ["POST"], FunctionExposure.Internal)),
        ]);

    /// <summary>Creates the resource, then sends a different change for every cause of a pause.</summary>
    private async Task AssertUpdatesPassAsync(
        Func<int, ManifestFile[]> snapshot,
        bool refusesCreation = false,
        Func<Task>? settle = null)
    {
        if (refusesCreation)
            await AssertCreationRefusedAsync(snapshot(0));

        await AssertAppliedAsync(snapshot(0));
        var change = 0;
        foreach (var cause in Causes)
        {
            if (settle is not null)
                await settle();
            var target = await PauseAsync(cause);
            await AssertAppliedAsync(snapshot(++change), cause);
            await ResumeAsync(target);
        }
    }

    private async Task AssertCreationRefusedAsync(ManifestFile[] files)
    {
        foreach (var cause in Causes)
        {
            var target = await PauseAsync(cause);
            await AssertBlockedAsync(files, cause);
            Assert.Equal(0, await DbContext.ResourceDeployments.CountDocumentsAsync(_ => true));
            await ResumeAsync(target);
        }
    }

    private async Task AssertAppliedAsync(ManifestFile[] files, string cause = "no pause")
    {
        var result = await Apply(files);
        Assert.True(
            result.Status == RepositoryPipelineStatus.ConfigurationApplied,
            $"{cause}: {result.Status}, {string.Join(", ", await BlockersAsync(result))}");
    }

    private async Task<IEnumerable<string>> BlockersAsync(RepositoryPipelineResult result) => (await Services
        .GetRequiredService<IMongoCollection<GitOperationReceipt>>()
        .Find(item => item.RunId == result.Context!.RunId && item.Blocker != null)
        .ToListAsync()).Select(item => $"{item.Kind}: {item.Blocker}");

    private async Task AssertBlockedAsync(ManifestFile[] files, string cause)
    {
        var result = await Apply(files);
        Assert.True(result.Status == RepositoryPipelineStatus.Blocked, $"{cause}: {result.Status}");
    }

    private async Task<DeploymentTarget> PauseAsync(string cause)
    {
        var target = await Targets.Find(item => item.Id == TestData.DefaultDeploymentTargetId).SingleAsync();
        await Targets.ReplaceOneAsync(
            item => item.Id == target.Id,
            cause switch
            {
                "turned off" => target with { AcceptsWorkloads = false },
                "evidence missing" => target with { Capabilities = DeploymentTargetCapabilities.Unknown(1) },
                "disabled" => target with { Enabled = false },
                _ => target with { AcceptsWorkloads = false, DeletionRequestedAtUtc = DateTime.UtcNow },
            });
        return target;
    }

    private Task ResumeAsync(DeploymentTarget target) => Targets.ReplaceOneAsync(item => item.Id == target.Id, target);

    private Task<ResourceDeployment> PlacementAsync() => DbContext.ResourceDeployments
        .Find(item => item.ResourceType == "pole/web-service")
        .SingleAsync();

    private static ManifestFile Hostname(int number)
    {
        var file = HostnameSnapshot($"api-{number}").Last();
        return new ManifestFile(
            $"hostname-{number}.yaml",
            file.Content.Replace("name: api-hostname", $"name: api-hostname-{number}", StringComparison.Ordinal));
    }

    private static ManifestFile[] WebSnapshot(string exposure, int change) => StageFiveWebSnapshot(spec =>
    {
        spec["exposure"] = exposure;
        spec["image"]!["tag"] = $"change-{change}";
    });

    private static ManifestFile[] Replace(
        ManifestFile[] files,
        string text,
        string replacement)
    {
        Assert.Contains(files, file => file.Content.Contains(text, StringComparison.Ordinal));
        return files.Select(file =>
                file with { Content = file.Content.Replace(text, replacement, StringComparison.Ordinal) })
            .ToArray();
    }
}
