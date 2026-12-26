// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Nodes;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Tenant1)]
public sealed class WebServiceStageFiveTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    [Fact]
    public async Task WebService_named_scope_admits_secret_binding_and_next_run_is_no_op()
    {
        var files = StageFiveWebSnapshot(_ => { }, withSecrets: true, scope: "application-scope");
        var initial = await Apply(files);
        Assert.Equal(RepositoryPipelineStatus.Blocked, initial.Status);
        var service = await Service();
        var scope = await DbContext.IsolationScopes
            .Find(item => item.TenantId == Data.TenantId && item.Name == "application-scope")
            .SingleAsync();
        Assert.Equal(scope.Id, service.IsolationScopeId);
        Assert.IsType<PreparedWebServiceLifecycle>(service.Lifecycle);
        await Supply();
        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Pipeline.ResumeAsync(initial.Context!)).Status);
        var configured = await Service();
        var events = await BusinessEvents();
        var releases = await Releases();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        Assert.Equal(configured.Revision, (await Service()).Revision);
        Assert.Equal(events, await BusinessEvents());
        Assert.Equal(releases, await Releases());
    }

    [Fact]
    public async Task WebService_named_scope_is_immutable_after_creation()
    {
        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply(StageFiveWebSnapshot(_ => { }))).Status);
        var initial = await Service();
        var result = await Apply(StageFiveWebSnapshot(_ => { }, scope: "different-scope"));
        Assert.Equal(RepositoryPipelineStatus.Blocked, result.Status);
        Assert.Equal(initial.IsolationScopeId, (await Service()).IsolationScopeId);
        Assert.Equal(initial.Revision, (await Service()).Revision);
    }

    [Fact]
    public async Task WebService_public_exposure_requires_current_target_ingress_capability()
    {
        var result = await Apply(StageFiveWebSnapshot(spec => spec["exposure"] = "Public"));
        Assert.Equal(RepositoryPipelineStatus.Blocked, result.Status);
        Assert.Equal(
            0,
            await WebServices.CountDocumentsAsync(
                Builders<WebService>.Filter.Eq(item => item.TenantId, Data.TenantId)));
        Assert.Equal(0, await Releases());
    }

    [Fact]
    public async Task WebService_internet_access_is_closed_by_default_and_repaired_from_the_declaration()
    {
        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply(StageFiveWebSnapshot(_ => { }))).Status);
        var closed = await Service();
        Assert.False(closed.Spec.InternetAccess);
        await WebServices.ReplaceOneAsync(
            item => item.Id == closed.Id,
            closed with { Spec = closed.Spec with { InternetAccess = true }, Revision = closed.Revision + 1 });
        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply(StageFiveWebSnapshot(_ => { }))).Status);
        Assert.False((await Service()).Spec.InternetAccess);

        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply(StageFiveWebSnapshot(spec => spec["internetAccess"] = true))).Status);
        Assert.True((await Service()).Spec.InternetAccess);
    }

    [Fact]
    public async Task WebService_metrics_come_from_the_declaration_and_are_repaired()
    {
        var files = StageFiveWebSnapshot(spec => spec["metrics"] = new JsonObject { ["port"] = 9090 });
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var declared = await Service();
        // The same state as REST `metrics: { "port": 9090 }`.
        Assert.Equal(new WebServiceMetricsDto(9090).ToDomain(), declared.Spec.Metrics);

        await WebServices.ReplaceOneAsync(
            item => item.Id == declared.Id,
            declared with { Spec = declared.Spec with { Metrics = null }, Revision = declared.Revision + 1 });
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        Assert.Equal(declared.Spec.Metrics, (await Service()).Spec.Metrics);

        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply(StageFiveWebSnapshot(_ => { }))).Status);
        Assert.Null((await Service()).Spec.Metrics);
    }

    [Fact]
    public async Task WebService_autoscaling_repairs_managed_policy_without_reacting_to_runtime_observations()
    {
        var files = StageFiveWebSnapshot(spec => spec["autoscaling"] = JsonNode.Parse(
            """
            {"minReplicas":2,"maxReplicas":4,"metric":{"type":"cpu","targetAverageUtilization":70}}
            """));
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var service = await Service();
        Assert.Equal(new AutoscalingSpec(2, 4, new AutoscalingMetric("cpu", 70)), service.Spec.Autoscaling);
        var releases = await Releases();
        await WebServices.ReplaceOneAsync(
            item => item.Id == service.Id,
            service with
            {
                Spec = service.Spec with
                {
                    Autoscaling = new AutoscalingSpec(1, 3, new AutoscalingMetric("memory", 50)),
                },
                Revision = service.Revision + 1,
            });
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var repaired = await Service();
        Assert.Equal(service.Spec.Autoscaling, repaired.Spec.Autoscaling);
        Assert.Equal(releases + 1, await Releases());
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == service.Id).SingleAsync();
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            item => item.Id == placement.Id,
            placement with
            {
                ObservedGeneration = placement.DesiredGeneration,
                State = new AppliedResourceDeploymentState(placement.DesiredGeneration, DateTime.UtcNow),
            });
        var events = await BusinessEvents();
        await Apply(files);
        Assert.Equal(repaired.Revision, (await Service()).Revision);
        Assert.Equal(releases + 1, await Releases());
        Assert.Equal(events, await BusinessEvents());
    }

    [Theory]
    [InlineData("replicas-and-autoscaling")]
    [InlineData("invalid-autoscaling")]
    [InlineData("fixedReplicas")]
    [InlineData("public-udp")]
    public async Task WebService_invalid_stage_five_configuration_rejects_entire_snapshot(string scenario)
    {
        var files = StageFiveWebSnapshot(spec =>
        {
            if (scenario is "replicas-and-autoscaling" or "invalid-autoscaling")
                spec["autoscaling"] = JsonNode.Parse(
                    """
                    {"minReplicas":1,"maxReplicas":4,"metric":{"type":"cpu","targetAverageUtilization":70}}
                    """);
            if (scenario == "replicas-and-autoscaling")
                spec["replicas"] = 2;
            if (scenario == "invalid-autoscaling")
                spec["autoscaling"]!["maxReplicas"] = 0;
            if (scenario == "fixedReplicas")
                spec["fixedReplicas"] = 5;
            if (scenario == "public-udp")
            {
                spec["exposure"] = "Public";
                spec["ports"]![0]!["protocol"] = "UDP";
            }
        });
        Assert.Equal(RepositoryPipelineStatus.InvalidSnapshot, (await Apply(files)).Status);
        Assert.Equal(
            0,
            await Inventory.CountDocumentsAsync(
                Builders<ManagedDeclaration>.Filter.Eq(item => item.TenantId, Data.TenantId)));
    }
}

[Collection(IntegrationTestCollection.Global)]
public sealed class WebServiceStageFiveGlobalTests(
    MongoReplicaSetFixture fixture
) : IsolatedDeclarativePipelineTestBase(fixture)
{
    [Fact]
    public async Task WebService_public_exposure_creates_generated_ingress_and_repairs_then_no_ops()
    {
        await EnablePublicWebTargetAsync();
        var files = StageFiveWebSnapshot(spec => spec["exposure"] = "Public");
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var service = await Service();
        Assert.Equal(WebServiceExposureMode.Public, service.Exposure.Mode);
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == service.Id).SingleAsync();
        Assert.NotNull(placement.ResolvedPlacement.Ingress);
        Assert.Single(placement.ResolvedPlacement.Ingress.Hostnames);
        Assert.EndsWith("." + Data.Hostname("apps"), placement.ResolvedPlacement.Ingress.Hostnames.Single());
        var releases = await Releases();
        var events = await BusinessEvents();
        await Apply(files);
        Assert.Equal(releases, await Releases());
        Assert.Equal(events, await BusinessEvents());
        await WebServices.ReplaceOneAsync(
            item => item.Id == service.Id,
            service with
            {
                Exposure = service.Exposure with { Mode = WebServiceExposureMode.Private },
                Revision = service.Revision + 1,
            });
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        Assert.Equal(WebServiceExposureMode.Public, (await Service()).Exposure.Mode);
        Assert.Equal(releases + 1, await Releases());
        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply(StageFiveWebSnapshot(spec => spec["exposure"] = "Private"))).Status);
        var privatePlacement = await DbContext.ResourceDeployments.Find(item => item.Id == placement.Id).SingleAsync();
        Assert.Null(privatePlacement.ResolvedPlacement.Ingress);
    }

    [Fact]
    public async Task WebService_public_retry_rolls_back_generated_domain_side_effects()
    {
        await EnablePublicWebTargetAsync();
        rejectNextWebServiceRevision = true;
        var result = await Apply(StageFiveWebSnapshot(spec => spec["exposure"] = "Public"));
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, result.Status);
        Assert.Equal(1, await Releases());
        Assert.Equal(
            1,
            await Fixture.Database
                .GetCollection<BsonDocument>("TenantDomainZones")
                .CountDocumentsAsync(Builders<BsonDocument>.Filter.Empty));
        Assert.Equal(
            1,
            await Fixture.Database
                .GetCollection<BsonDocument>("HostnameBindings")
                .CountDocumentsAsync(Builders<BsonDocument>.Filter.Empty));
        Assert.False(rejectNextWebServiceRevision);
    }
}
