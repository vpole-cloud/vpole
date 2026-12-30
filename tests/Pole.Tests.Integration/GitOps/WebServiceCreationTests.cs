// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A user creates a service in one step. A declaration prepares it first and then gives it its configuration, because
///     a Secret has to be bound between the two. Both are refused for the same reasons.
/// </summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class WebServiceCreationTests(
    MongoReplicaSetFixture fixture
) : WebServiceCommandTestBase(fixture)
{
    /// <summary>
    ///     A declared service is configured in a second step, so it has a second revision with an event of its own, its
    ///     first release belongs to that revision, and it keeps the names that its declaration was accepted with.
    /// </summary>
    private static readonly string[] ExpectedDifferences =
    [
        "Events.1",
        "Events.2",
        "ResourceDeployments.ResourceRevision",
        "ResourceDeployments.Revision",
        "ResourceDeployments.DesiredGeneration",
        "ResourceDeployments.State.Generation",
        "WebServices.ActiveRevision",
        "WebServices.ConfigurationRevision",
        "WebServices.Revision",
        "WebServices.DeclaredPlacement",
        "release-2",
        "release-1",
    ];

    [Theory]
    [InlineData(WebServiceExposureMode.Private)]
    [InlineData(WebServiceExposureMode.Public)]
    public async Task Only_the_number_of_steps_differs_from_a_declared_service(WebServiceExposureMode exposure)
    {
        await PrepareAsync();
        await EnablePublicWebTargetAsync();
        var before = await UsageAsync();
        await ApplyFilesAsync(WithoutSecret(Declaration(exposure: exposure.ToString())), "created");
        var declared = await UsageAsync();

        Saved(await SendAsync(Creation() with { Exposure = exposure }));

        // The second step also opens the service, and that is one more audit record.
        await AssertDifferencesAsync(
            exposure is WebServiceExposureMode.Public ? ["Audit.1", .. ExpectedDifferences] : ExpectedDifferences);
        var requested = await UsageAsync();
        Assert.True(declared[CpuQuota.QuotaKey.Value] > before[CpuQuota.QuotaKey.Value]);
        Assert.All(
            declared,
            item => Assert.Equal(item.Value - before.GetValueOrDefault(item.Key), requested[item.Key] - item.Value));
        Assert.Equal(
            exposure is WebServiceExposureMode.Public,
            (await PlacementAsync(Requested)).ResolvedPlacement.Ingress is not null);
        var release = Assert.Single(await ReleasesOfAsync(await ServiceAsync()));
        Assert.Equal(
            (1L, WebServiceReleaseAction.Create, Data.UserId),
            (release.ResourceRevision, release.Action, release.ActorUserId));
    }

    /// <summary>Both wait for the build without a release and without anything in the cluster.</summary>
    [Fact]
    public async Task A_service_from_a_build_waits_like_a_prepared_one()
    {
        await PrepareAsync();
        var preparation = await PreparationAsync(Declared);
        var creation = Creation() with
        {
            CreationMode = WebServiceCreationMode.SourceBuild,
            Spec = Creation().Spec with { Image = null },
        };
        Saved(
            await SendAsync(
                preparation with
                {
                    Spec = creation.Spec,
                    Accepted = preparation.Accepted with { BuildConfigurationId = ObjectId.GenerateNewId().ToString() },
                }));

        Saved(await SendAsync(creation));

        // Git already knows the build, and REST learns it when the build configuration is created.
        await AssertDifferencesAsync(
        [
            "Events.1", "WebServices.Spec.Image._t", "WebServices.Spec.Image.ConfigurationId",
            "WebServices.DeclaredPlacement"
        ]);
        var service = await ServiceAsync();
        Assert.IsType<PreparedWebServiceLifecycle>(service.Lifecycle);
        Assert.IsType<UnboundSourceBuildImage>(service.Spec.Image);
        Assert.Empty(await ReleasesOfAsync(service));
    }

    /// <summary>The scope and the profile of the request may be omitted, and then the group and the catalog decide.</summary>
    [Fact]
    public async Task Without_a_placement_the_defaults_are_used()
    {
        await PrepareAsync();
        var group = await DbContext.ResourceGroups.Find(item => item.Name == Group).SingleAsync();

        Saved(await SendAsync(Creation() with { Placement = null }));

        Assert.Equal(group.DefaultIsolationScopeId, (await ServiceAsync()).IsolationScopeId);
        Assert.Equal(
            TestData.DefaultComputeProfileId,
            (await PlacementAsync(Requested)).ResolvedPlacement.Compute.ComputeProfileId);
    }

    [Fact]
    public async Task A_name_that_breaks_the_rule_is_refused()
    {
        await PrepareAsync();
        var tooLong = new string('a', WebServiceName.MaximumLength + 1);

        foreach (var name in new[] { tooLong, "Orders", "orders-" })
        {
            Assert.Equal("Name", Assert.Single(await ErrorsAsync(Creation(name))));
            Assert.NotEqual(
                RepositoryPipelineStatus.ConfigurationApplied,
                (await Apply(WithoutSecret(Declaration(name: name)), commit: name)).Status);
        }

        await AssertNothingAddedAsync();
        // The same request with a good name is accepted.
        Saved(await SendAsync(Creation(new string('a', WebServiceName.MaximumLength))));
    }

    [Fact]
    public async Task A_taken_name_is_refused()
    {
        await PrepareAsync();
        Saved(await SendAsync(Creation(Declared)));
        var before = await CountsAsync();
        var usage = await UsageAsync();

        Assert.IsType<WebServiceNameAlreadyExists>(Refused(await SendAsync(Creation(Declared))));
        await AssertBlockedAsync(await Apply(WithoutSecret(Declaration())), nameof(DeclarationAdoptionRequired));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
    }

    [Fact]
    public async Task An_exhausted_quota_is_refused()
    {
        await PrepareAsync();
        var usage = await UsageAsync();
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    Data.TenantId,
                    QuotaDelta.Create([new QuotaValue(CpuQuota.QuotaKey, usage[CpuQuota.QuotaKey.Value])]),
                    DateTime.UtcNow));

        Assert.IsType<QuotaExecutionError>(Refused(await SendAsync(Creation())));
        await AssertBlockedAsync(await Apply(WithoutSecret(Declaration())), "QuotaUnavailable");

        await AssertNothingAddedAsync();
        Assert.Equal(usage, await UsageAsync());
    }

    [Fact]
    public async Task A_public_service_needs_a_cluster_with_public_access()
    {
        await PrepareAsync();
        var usage = await UsageAsync();
        var open = Creation() with { Exposure = WebServiceExposureMode.Public };

        Assert.IsType<DeploymentTargetPublicIngressAdmissionError>(Refused(await SendAsync(open)));
        Assert.Equal(
            RepositoryPipelineStatus.Blocked,
            (await Apply(WithoutSecret(Declaration(exposure: nameof(WebServiceExposureMode.Public))))).Status);

        await AssertNothingAddedAsync();
        Assert.Equal(usage, await UsageAsync());
        // The same request is accepted as private, and as public when the cluster has public access.
        Saved(await SendAsync(open with { Exposure = WebServiceExposureMode.Private }));
        await EnablePublicWebTargetAsync();
        Saved(await SendAsync(open with { Name = "opened" }));
    }

    [Fact]
    public async Task A_disabled_profile_and_an_unknown_one_get_the_same_answer()
    {
        await PrepareAsync();
        await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .UpdateOneAsync(
                item => item.Id == TestData.DefaultComputeProfileId,
                Builders<ComputeProfile>.Update.Set(item => item.IsEnabled, false));

        foreach (var profile in new[] { "small", "missing", "Not A Name" })
            Assert.Equal(
                new WebServiceReferenceUnavailable(WebServiceReference.ComputeProfile, profile),
                Refused(await SendAsync(Creation() with { Placement = new WebServicePlacementSpec(Scope, profile) })));
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(WithoutSecret(Declaration()))).Status);

        await AssertNothingAddedAsync();
    }

    /// <summary>A binding names its consumer, so a user adds a Secret after the creation.</summary>
    [Fact]
    public async Task A_new_service_cannot_use_a_Secret_yet()
    {
        await PrepareAsync();

        Assert.Equal(
            "Spec.Config",
            Assert.Single(await ErrorsAsync(Creation() with { Spec = Spec("one", "production", Token) })));
        Assert.Equal(
            RepositoryPipelineStatus.Blocked,
            (await Apply(
            [
                .. Declaration()
                    .Select(file => file with
                    {
                        Content = file.Content.Replace(Token, "missing-token", StringComparison.Ordinal),
                    }),
            ])).Status);

        await AssertNothingAddedAsync();
    }

    /// <summary>A role in one group gives nothing in another one, and the scope is looked up in the group itself.</summary>
    [Fact]
    public async Task A_user_creates_only_in_a_group_where_they_may()
    {
        await PrepareAsync();
        var group = await DbContext.ResourceGroups.Find(item => item.Name == Group).SingleAsync();
        var hidden = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("hidden"));

        Assert.IsType<TenantPermissionRequired>(await RejectedAsync(Creation(), Role(group.Id, TenantRole.Viewer)));
        var member = Role(group.Id, TenantRole.Member);
        Assert.Equal(
            (await RejectedAsync(Creation() with { ResourceGroup = "missing" }, member)).ToString(),
            (await RejectedAsync(Creation() with { ResourceGroup = hidden.Name }, member)).ToString()!.Replace(
                hidden.Name,
                "missing",
                StringComparison.Ordinal));
        Assert.Equal(
            new WebServiceReferenceUnavailable(WebServiceReference.IsolationScope, Scope),
            Refused(
                await SendAsync(Creation() with { ResourceGroup = hidden.Name }, Role(hidden.Id, TenantRole.Member))));
        await AssertNothingAddedAsync();

        Saved(await SendAsync(Creation(), member));
        Assert.Equal(group.Id, (await ServiceAsync()).ResourceGroupId);

        async Task<object> RejectedAsync(CreateWebService command, ResourceGroupRoles roles) =>
            Assert.IsType<PipelineRejected>((await SendAsync(command, roles)).Value).Reason;

        static ResourceGroupRoles Role(string id, TenantRole role) =>
            new([new KeyValuePair<string, TenantRole>(id, role)]);
    }

    [Fact]
    public async Task An_automation_actor_prepares_a_service_and_never_creates_it()
    {
        await PrepareAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(Creation(), new Automation()));

        await AssertNothingAddedAsync();
    }

    /// <summary>The service of <see cref="WebServiceCommandTestBase.Declaration" /> without its Secret.</summary>
    private CreateWebService Creation(string name = Requested) => new(
        Data.TenantId,
        name,
        Group,
        WebServiceCreationMode.Image,
        Spec("one", "production", secret: null),
        ["web"],
        WebServiceExposureMode.Private,
        Replicas: 2,
        new WebServicePlacementSpec(Scope, "small"));

    private static ManifestFile[] WithoutSecret(ManifestFile[] files) =>
    [
        .. files.Where(file => file.Path != "binding.yaml")
            .Select(file => file with
            {
                Content = string.Join(
                    '\n',
                    file.Content
                        .Split('\n')
                        .Where(line => !line.Contains("secretEnvironment:", StringComparison.Ordinal))),
            }),
    ];

    private async Task<string[]> ErrorsAsync(CreateWebService command)
    {
        var rejected = Assert.IsType<PipelineRejected>((await SendAsync(command)).Value);
        return [.. Assert.IsType<RequestValidationRejected>(rejected.Reason).Errors.Select(error => error.Key)];
    }

    /// <summary>Only the cache of the groups is there, which <see cref="WebServiceCommandTestBase.PrepareAsync" /> applies.</summary>
    private async Task AssertNothingAddedAsync()
    {
        Assert.Empty(await WebServices.Find(FilterDefinition<WebService>.Empty).ToListAsync());
        Assert.Equal(
            1,
            await DbContext.ResourceDeployments.CountDocumentsAsync(
                Builders<Pole.Features.ResourceDeployments.Domain.ResourceDeployment>.Filter.Empty));
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<WebServiceRelease>("WebServiceReleases")
                .CountDocumentsAsync(FilterDefinition<WebServiceRelease>.Empty));
    }
}
