// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.Domains.Contracts;
using Pole.Features.Domains.Domain;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceConnections;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Global4)]
public sealed class WebServiceCommandParityTests(
    MongoReplicaSetFixture fixture
) : WebServiceCommandTestBase(fixture)
{
    [Theory]
    [InlineData(WebServiceExposureMode.Private)]
    [InlineData(WebServiceExposureMode.Public)]
    public async Task Creation_ends_in_the_same_state(WebServiceExposureMode exposure)
    {
        await PrepareAsync();
        await EnablePublicWebTargetAsync();
        var before = await UsageAsync();
        await ApplyFilesAsync(Declaration(exposure: exposure.ToString()), "created");
        var declared = await UsageAsync();

        await CreateAsync(exposure: exposure);

        await AssertSameStateAsync();
        Assert.True(declared[CpuQuota.QuotaKey.Value] > before[CpuQuota.QuotaKey.Value]);
        Assert.Equal(Growth(before, declared), Growth(declared, await UsageAsync()));
        // Only a public service stores the settings of its address.
        Assert.Equal(
            exposure is WebServiceExposureMode.Public,
            (await PlacementAsync(Requested)).ResolvedPlacement.Ingress is not null);
        var byUser = Assert.Single(await ReleasesOfAsync(await ServiceAsync()));
        Assert.Equal((Data.UserId, null), (byUser.ActorUserId, byUser.Provenance));
        var byGit = Assert.Single(await ReleasesOfAsync(await ServiceAsync(Declared)));
        Assert.Null(byGit.ActorUserId);
        Assert.IsType<GitOpsReleaseProvenance>(byGit.Provenance);
    }

    [Theory]
    [InlineData(WebServiceExposureMode.Private, WebServiceExposureMode.Public)]
    [InlineData(WebServiceExposureMode.Public, WebServiceExposureMode.Private)]
    [InlineData(WebServiceExposureMode.Public, WebServiceExposureMode.Public)]
    public async Task A_change_ends_in_the_same_state(WebServiceExposureMode from, WebServiceExposureMode to)
    {
        await PrepareAsync();
        await EnablePublicWebTargetAsync();
        await ApplyFilesAsync(Declaration(exposure: from.ToString()), "created");
        await CreateAsync(exposure: from);
        var before = await UsageAsync();

        await ApplyFilesAsync(Declaration("two", "changed", exposure: to.ToString(), replicas: 3), "changed");
        var declared = await UsageAsync();
        Saved(await SendAsync(Change("two", "changed", exposure: to, replicas: 3, expected: await VersionAsync())));

        await AssertSameStateAsync();
        Assert.Equal(Growth(before, declared), Growth(declared, await UsageAsync()));
        Assert.Equal(
            to is WebServiceExposureMode.Public,
            (await PlacementAsync(Requested)).ResolvedPlacement.Ingress is not null);
    }

    /// <summary>The version moves for both entries when only the placement gets other settings.</summary>
    [Fact]
    public async Task A_change_of_only_the_placement_ends_in_the_same_state_and_moves_the_version()
    {
        await PrepareAsync();
        await AddLargeProfileAsync();
        await ApplyFilesAsync(Declaration(), "created");
        await CreateAsync();
        var (declared, requested) = (await VersionAsync(Declared), await VersionAsync());

        await ApplyFilesAsync(Declaration(replicas: 3), "scaled");
        Saved(await SendAsync(Change(replicas: 3)));
        await AssertSameStateAsync();
        Assert.Equal(declared.Revision + 1, (await VersionAsync(Declared)).Revision);
        Assert.Equal(requested.Revision + 1, (await VersionAsync()).Revision);

        await ApplyFilesAsync(Declaration(replicas: 3, compute: "large"), "large");
        Saved(await SendAsync(Change(replicas: 3, compute: "large")));
        Assert.Equal(declared.Revision + 2, (await VersionAsync(Declared)).Revision);
        Assert.Equal(requested.Revision + 2, (await VersionAsync()).Revision);
        // Only a manifest stores the name of its profile in the service.
        Assert.Equal("large", (await ServiceAsync(Declared)).DeclaredPlacement!.ComputeProfileName);
        Assert.Equal("small", (await ServiceAsync()).DeclaredPlacement!.ComputeProfileName);
        Assert.Equal(
            (await StateAsync(Declared))["ResourceDeployments"],
            (await StateAsync(Requested))["ResourceDeployments"]);
    }

    [Fact]
    public async Task A_change_of_only_the_tags_ends_in_the_same_state_and_leaves_the_pods_running()
    {
        await PrepareAsync();
        await ApplyFilesAsync(Declaration(), "created");
        await CreateAsync();
        var (declared, requested) = (await PlacementAsync(Declared), await PlacementAsync(Requested));
        var tagged = Declaration()
            .Select(file => file with { Content = file.Content.Replace("tags: [web]", "tags: [web, shop]") })
            .ToArray();

        await ApplyFilesAsync(tagged, "tagged");
        Saved(await SendAsync(Change() with { Tags = ["web", "shop"] }));

        await AssertSameStateAsync();
        Assert.Equal(["shop", "web"], (await ServiceAsync(Declared)).Tags.Order());
        Assert.Equal(declared.DesiredGeneration, (await PlacementAsync(Declared)).DesiredGeneration);
        Assert.Equal(requested.DesiredGeneration, (await PlacementAsync(Requested)).DesiredGeneration);
    }

    /// <summary>
    ///     A manifest without the field keeps the connections, so the plan is accepted and only the command sees that their
    ///     names are taken now.
    /// </summary>
    [Fact]
    public async Task A_manifest_cannot_reuse_the_name_of_a_connection_that_it_keeps()
    {
        await PrepareAsync();
        await ApplyFilesAsync(Declaration(), "created");
        var connection = new ManifestFile(
            "connection.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: ResourceConnection
              metadata: { name: cache }
              spec:
                source: { kind: WebService, name: {{Declared}} }
                destination: { kind: RedisService, name: {{Cache}} }
                endpoint: redis
              """);
        await ApplyFilesAsync(
            [.. WithField("connectionEnvironment: { CACHE: { connection: cache, valueKind: Host } }"), connection],
            "connected");
        Assert.Contains("CACHE", (await ServiceAsync(Declared)).Spec.Config.ConnectionEnvironmentReferences.Keys);
        var before = await CountsAsync();

        await AssertBlockedAsync(await Apply([.. Reused(), connection], commit: "reused"), "KeptConnectionConflict");
        Assert.Equal(before, await CountsAsync());

        await ApplyFilesAsync(
            [
                .. Reused()
                    .Select(file => file with
                    {
                        Content = file.Content.Replace("tags: [web]", "connectionEnvironment: {}\n  tags: [web]"),
                    }),
                connection,
            ],
            "removed");
        var config = (await ServiceAsync(Declared)).Spec.Config;
        Assert.Empty(config.ConnectionEnvironmentReferences);
        Assert.Equal("own", config.EnvironmentVariables["CACHE"]);

        static ManifestFile[] WithField(string field) =>
        [
            .. Declaration()
                .Select(file => file with { Content = file.Content.Replace("tags: [web]", $"{field}\n  tags: [web]") }),
        ];

        static ManifestFile[] Reused() =>
        [
            .. Declaration()
                .Select(file => file with
                {
                    Content = file.Content.Replace("APP_MODE: production", "APP_MODE: production, CACHE: own"),
                }),
        ];
    }

    /// <summary>The console refuses the same change and names the same reason.</summary>
    [Fact]
    public async Task A_manifest_cannot_remove_a_port_that_another_service_uses()
    {
        await PrepareAsync();
        await ApplyFilesAsync(Declaration(), "created");
        await CreateAsync();
        var worker = Declaration()
            .Select(file => file with
            {
                Content = file.Content.Replace(
                    "ports: [{ name: http, servicePort: 80, targetPort: \"8080\", protocol: TCP }]",
                    "ports: []"),
            })
            .ToArray();
        await Services.ConnectAsync(
            Data,
            "caller",
            new ResourceReference("WebService", Requested),
            new ResourceReference("WebService", Declared),
            "http");

        await AssertBlockedAsync(await Apply(worker, commit: "worker"), "ConnectedPortRemoved");
        Assert.Single((await ServiceAsync(Declared)).Spec.Config.PortMappings);
    }

    /// <summary>
    ///     New settings of the cluster are for services that become public later. Before, Git stopped with a conflict at
    ///     every change of a service that was public already.
    /// </summary>
    [Fact]
    public async Task A_public_service_keeps_its_ingress_settings_when_those_of_the_cluster_change()
    {
        await PrepareAsync();
        await EnablePublicWebTargetAsync();
        await ApplyFilesAsync(Declaration(exposure: "Public"), "created");
        await CreateAsync(exposure: WebServiceExposureMode.Public);
        var stored = (await PlacementAsync(Declared)).ResolvedPlacement.Ingress!;
        var targets = Fixture.Database.GetCollection<DeploymentTarget>("DeploymentTargets");
        var target = await targets.Find(item => item.Id == TestData.DefaultDeploymentTargetId).SingleAsync();
        await targets.ReplaceOneAsync(
            item => item.Id == target.Id,
            (target with
            {
                Revision = target.Revision + 1,
                WorkloadConfiguration = target.WorkloadConfiguration with
                {
                    Revision = target.WorkloadConfiguration.Revision + 1,
                    Ingress = DeploymentTargetIngressConfiguration.Create(
                        "other",
                        "other-issuer",
                        target.WorkloadConfiguration.Ingress!.PublicBaseDomain),
                },
            }).AttestForTests());
        var releases = (await ReleasesOfAsync(await ServiceAsync(Declared))).Count;

        await ApplyFilesAsync(Declaration(exposure: "Public"), "unchanged");
        Assert.Equal(releases, (await ReleasesOfAsync(await ServiceAsync(Declared))).Count);
        await ApplyFilesAsync(Declaration("two", exposure: "Public"), "changed");
        Saved(await SendAsync(Change("two", exposure: WebServiceExposureMode.Public)));

        await AssertSameStateAsync();
        foreach (var name in new[] { Declared, Requested })
            Assert.Equal(
                (stored.IngressClassName, stored.ClusterIssuerName),
                ((await PlacementAsync(name)).ResolvedPlacement.Ingress!.IngressClassName,
                    (await PlacementAsync(name)).ResolvedPlacement.Ingress!.ClusterIssuerName));
        Assert.Equal("traefik", stored.IngressClassName);
    }

    /// <summary>
    ///     Git removes a declared connection by an operation of its own and waits for its cleanup; a user removes it with
    ///     the service. After that cleanup both services must be in the same state.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deletion_ends_in_the_same_state(bool connected)
    {
        await PrepareAsync();
        var before = await UsageAsync();
        ManifestFile[] files = connected ? [.. Declaration(), DeclaredConnection()] : Declaration();
        await ApplyFilesAsync(files, "created");
        var service = await CreateAsync();
        if (connected)
            await ConnectAsync("manual");

        var run = await RemoveFromRepositoryAsync(Groups());
        if (connected)
        {
            await CleanUpConnectionsOfAsync(Declared);
            await ResumeConnectionLifecycleAsync(run);
        }

        var confirmation = await ConfirmationAsync(service);
        Assert.Equal(connected, confirmation is not null);
        Saved(await SendAsync(Deletion(confirmation, expected: await VersionAsync())));
        if (connected)
            await CleanUpConnectionsOfAsync(Requested);

        await AssertSameStateAsync();
        Assert.Equal(before, await UsageAsync());
        Assert.All(
            await WebServices.Find(FilterDefinition<WebService>.Empty).ToListAsync(),
            item => Assert.IsType<DeletingWebServiceLifecycle>(item.Lifecycle));
        Assert.Equal(0, await Connections.CountDocumentsAsync(FilterDefinition<ResourceConnection>.Empty));
    }

    /// <summary>Nobody declared these hostnames. A user removes them with the service, and Git waits for the user.</summary>
    [Fact]
    public async Task Only_a_user_deletes_a_service_with_a_custom_hostname()
    {
        await PrepareAsync();
        await EnablePublicWebTargetAsync();
        await ApplyFilesAsync(Declaration(exposure: "Public"), "created");
        await CreateAsync(exposure: WebServiceExposureMode.Public);
        await AddHostnameAsync(Requested);
        // The hostname needs a public service.
        Assert.IsType<WebServicePublicExposureRequired>(
            Assert.IsType<WebServiceDependencyUnavailable>(Refused(await SendAsync(Change()))).Cause.Value);

        // The approved plan did not show the hostname that somebody adds now.
        var run = await RunRemovalAsync(Groups(), () => AddHostnameAsync(Declared));
        Assert.Contains(run.Diagnostics, item => item.Code == nameof(GitLifecycleApprovalStale));
        Assert.IsType<ActiveWebServiceLifecycle>((await ServiceAsync(Declared)).Lifecycle);

        Saved(await SendAsync(Deletion()));
        Assert.IsType<DeletingWebServiceLifecycle>((await ServiceAsync()).Lifecycle);

        async Task AddHostnameAsync(string name)
        {
            var service = await ServiceAsync(name);
            var placement = await PlacementAsync(name);
            var zone = await Fixture.Database
                .GetCollection<TenantDomainZone>("TenantDomainZones")
                .Find(item => item.TenantId == Data.TenantId)
                .SingleAsync();
            using var session = await Fixture.Client.StartSessionAsync();
            session.StartTransaction();
            Assert.IsType<HostnameBindingSnapshot>(
                (await Services.GetRequiredService<CreateCustomHostnameBinding>()(
                    new CreateCustomHostnameBindingRequest(
                        Id(),
                        Data.TenantId,
                        zone.Id,
                        placement.ResolvedPlacement.DeploymentTargetId,
                        WebServiceResourceDeployment.ResourceType,
                        service.Id,
                        placement.Id,
                        $"custom-{name}",
                        $"custom-{name}"),
                    session)).Value);
            await session.CommitTransactionAsync();
        }
    }

    [Fact]
    public async Task A_taken_name_is_refused()
    {
        await PrepareAsync();
        Saved(await SendAsync(await PreparationAsync(Declared)));
        var before = await CountsAsync();
        var usage = await UsageAsync();

        Assert.IsType<WebServiceNameAlreadyExists>(Refused(await SendAsync(await PreparationAsync(Declared))));
        await AssertBlockedAsync(await Apply(Declaration()), nameof(DeclarationAdoptionRequired));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
    }

    [Fact]
    public async Task An_exhausted_quota_is_refused()
    {
        await PrepareAsync();
        await ApplyFilesAsync(Declaration(), "created");
        await CreateAsync();
        var usage = await UsageAsync();
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    Data.TenantId,
                    QuotaDelta.Create([new QuotaValue(CpuQuota.QuotaKey, usage[CpuQuota.QuotaKey.Value])]),
                    DateTime.UtcNow));
        var before = await CountsAsync();

        await AssertBlockedAsync(await Apply(Declaration(replicas: 4), commit: "larger"), "QuotaUnavailable");
        Assert.IsType<QuotaExecutionError>(Refused(await SendAsync(Change(replicas: 4))));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
    }

    [Fact]
    public async Task A_disabled_compute_profile_is_refused_only_for_a_new_choice()
    {
        await PrepareAsync();
        await AddLargeProfileAsync();
        await ApplyFilesAsync(Declaration(), "created");
        await CreateAsync();
        await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .UpdateManyAsync(
                FilterDefinition<ComputeProfile>.Empty,
                Builders<ComputeProfile>.Update.Set(item => item.IsEnabled, false));
        var before = await CountsAsync();

        Assert.Equal(
            new WebServiceReferenceUnavailable(WebServiceReference.ComputeProfile, "large"),
            Refused(await SendAsync(Change("two", compute: "large"))));
        Assert.Equal(
            RepositoryPipelineStatus.Blocked,
            (await Apply(Declaration("two", compute: "large"), commit: "large")).Status);
        Assert.Equal(before, await CountsAsync());

        await ApplyFilesAsync(Declaration("two"), "same-profile");
        Saved(await SendAsync(Change("two", compute: "small")));
        await AssertSameStateAsync();
    }

    private static Dictionary<string, long> Growth(Dictionary<string, long> from, Dictionary<string, long> to) =>
        to.ToDictionary(item => item.Key, item => item.Value - from.GetValueOrDefault(item.Key));

    private static ManifestFile DeclaredConnection() => new(
        "connection.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: ResourceConnection
          metadata: { name: declared }
          spec:
            source: { kind: WebService, name: {{Declared}} }
            destination: { kind: RedisService, name: {{Cache}} }
            endpoint: redis
          """);

    /// <summary>Records what the reconciler does when the network policies of the service's connections are gone.</summary>
    private async Task CleanUpConnectionsOfAsync(string name)
    {
        var id = (await ServiceAsync(name)).Id;
        foreach (var connection in await Connections.Find(item => item.SourceResourceId == id).ToListAsync())
        foreach (var target in Assert.IsType<DeletingResourceConnection>(connection.Lifecycle).Targets)
            await Services.GetRequiredService<RecordResourceConnectionCleanup>()(
                connection.TenantId,
                connection.Id,
                target.Snapshot.PolicyLocation,
                connection.Generation,
                null);
    }
}
