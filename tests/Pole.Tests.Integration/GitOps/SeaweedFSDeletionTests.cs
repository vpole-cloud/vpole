// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>The deletion of an instance by a user and by Git, and what happens to its connections.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class SeaweedFSDeletionTests(
    MongoReplicaSetFixture fixture
) : SeaweedFSCommandTestBase(fixture)
{
    private const string Consumer = "consumer";

    /// <summary>
    ///     Git removes a declared connection by an operation of its own and waits for its cleanup; a user removes it with
    ///     the instance. After that cleanup both instances must be in the same state.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deletion_ends_in_the_same_state(bool connected)
    {
        ManifestFile[] files = connected ? [.. Declaration(), DeclaredConsumer()] : Declaration();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        Saved(await SendAsync(Creation()));
        if (connected)
            await ConnectAsync("manual", RedisResourceDeployment.ResourceType, await ConsumerIdAsync());
        var usage = await UsageAsync();

        string[] kept = connected ? ["ResourceGroup", "RedisService"] : ["ResourceGroup"];
        var run = await RemoveFromRepositoryAsync(files, kept);
        if (connected)
        {
            await CleanUpConnectionsAsync(Declared);
            await ResumeConnectionLifecycleAsync(run);
        }

        var confirmation = (await DeletionAsync()).Confirmation;
        Assert.Equal(connected, confirmation is not null);
        Saved(await SendAsync(Deletion(confirmation)));
        if (connected)
            await CleanUpConnectionsAsync(Requested);

        await AssertSameStateAsync();
        // The data stays until the deadline, and so does its quota.
        Assert.Equal(usage, await UsageAsync());
        foreach (var name in new[] { Declared, Requested })
        {
            var deleting = Assert.IsType<DeletingSeaweedFSLifecycle>((await InstanceAsync(name)).Lifecycle);
            Assert.True(deleting.DeletionDeadlineUtc > deleting.RequestedAtUtc);
            Assert.Equal(ResourceDeploymentOperation.Apply, (await PlacementAsync(name)).DesiredOperation);
        }

        Assert.Empty(await ConnectionsAsync());
    }

    [Fact]
    public async Task A_user_deletes_only_the_connections_that_they_confirmed()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        var service = await CreateWebServiceAsync();
        await ConnectAsync("first", WebServiceResourceDeployment.ResourceType, service.Id);
        var first = await DeletionAsync();
        await ConnectAsync("second", WebServiceResourceDeployment.ResourceType, service.Id);
        var both = await DeletionAsync();
        var before = await CountsAsync();

        foreach (var outdated in new[] { null, first.Confirmation, "invented" })
            Assert.IsType<SeaweedFSConnectionsNotConfirmed>(Refused(await SendAsync(Deletion(outdated))));

        Assert.Equal(before, await CountsAsync());
        Assert.IsType<ActiveSeaweedFSLifecycle>((await InstanceAsync(Requested)).Lifecycle);
        Assert.All(await ConnectionsAsync(), item => Assert.IsType<ActiveResourceConnection>(item.Lifecycle));
        Assert.Equal(["first", "second"], both.Visible.Select(item => item.Name));
        Assert.All(both.Visible, item => Assert.Equal((service.Name, Requested), (item.Source.Name, item.Destination.Name)));
        Assert.Equal(0, both.HiddenCount);

        Saved(await SendAsync(Deletion(both.Confirmation)));
        Assert.All(await ConnectionsAsync(), item => Assert.IsType<DeletingResourceConnection>(item.Lifecycle));
    }

    [Fact]
    public async Task Git_does_not_remove_a_connection_that_its_approved_plan_did_not_list()
    {
        var files = Declaration();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var service = await CreateWebServiceAsync();

        var run = await RunRemovalAsync(
            files,
            ["ResourceGroup"],
            () => ConnectAsync("late", WebServiceResourceDeployment.ResourceType, service.Id, Declared));

        Assert.Contains(run.Diagnostics, item => item.Code == nameof(GitLifecycleApprovalStale));
        Assert.IsType<ActiveSeaweedFSLifecycle>((await InstanceAsync(Declared)).Lifecycle);
        Assert.IsType<ActiveResourceConnection>(Assert.Single(await ConnectionsAsync()).Lifecycle);
    }

    /// <summary>The user confirms again, as for the first deletion, or sends no confirmation at all.</summary>
    [Fact]
    public async Task A_repeated_deletion_changes_nothing()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        await ConnectAsync("only", WebServiceResourceDeployment.ResourceType, (await CreateWebServiceAsync()).Id);
        var confirmation = (await DeletionAsync()).Confirmation;
        Saved(await SendAsync(Deletion(confirmation)));
        var (deleting, placement, before) =
            (await InstanceAsync(Requested), await PlacementAsync(Requested), await CountsAsync());

        Saved(await SendAsync(Deletion(confirmation)));
        Saved(await SendAsync(Deletion()));

        var repeated = await InstanceAsync(Requested);
        Assert.Equal((deleting.Revision, deleting.Lifecycle), (repeated.Revision, repeated.Lifecycle));
        Assert.Equal(placement.Revision, (await PlacementAsync(Requested)).Revision);
        Assert.Equal(before, await CountsAsync());
    }

    /// <summary>
    ///     While one end of a connection is not active, the other end cannot be changed. So the connection goes with the
    ///     deletion, and a restore does not bring it back.
    /// </summary>
    [Fact]
    public async Task A_connected_web_service_can_be_changed_after_the_deletion_and_after_a_restore()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        var service = await CreateWebServiceAsync();
        await ConnectAsync("objects", WebServiceResourceDeployment.ResourceType, service.Id);
        await ChangeAsync(service, "connected");

        Saved(await SendAsync(Deletion((await DeletionAsync()).Confirmation)));

        await ChangeAsync(service, "deleted");
        await CleanUpConnectionsAsync(Requested);
        await ChangeAsync(service, "cleaned");

        Saved(await SendAsync(new RestoreSeaweedFS(Data.TenantId, Requested)));

        Assert.IsType<ActiveSeaweedFSLifecycle>((await InstanceAsync(Requested)).Lifecycle);
        Assert.Empty(await ConnectionsAsync());
        await ChangeAsync(service, "restored");
        await ConnectAsync("objects", WebServiceResourceDeployment.ResourceType, service.Id);
    }

    private static DeleteSeaweedFS Deletion(IntegrationTestData data, string? confirmation) =>
        new(data.TenantId, Requested, ConfirmedConnections: confirmation);

    private DeleteSeaweedFS Deletion(string? confirmation = null) => Deletion(Data, confirmation);

    /// <summary>A Redis service of the same source, connected to the declared instance.</summary>
    private static ManifestFile DeclaredConsumer() => new(
        "consumer.yaml",
        $$"""
          apiVersion: pole.io/v1alpha1
          kind: RedisService
          metadata:
            name: {{Consumer}}
          spec:
            resourceGroup: objects
            placement:
              deploymentTarget: lab
              computeProfile: small
            storage:
              sizeGb: 4
              profile: redis-storage
            tags: []
          ---
          apiVersion: pole.io/v1alpha1
          kind: ResourceConnection
          metadata:
            name: declared
          spec:
            source: { kind: RedisService, name: {{Consumer}} }
            destination: { kind: SeaweedFSService, name: {{Declared}} }
            endpoint: s3
          """);

    private async Task<string> ConsumerIdAsync() =>
        (await RedisResources.Find(item => item.Name == Consumer).SingleAsync()).Id;

    private async Task ConnectAsync(
        string name,
        ResourceTypeId sourceType,
        string sourceId,
        string destination = Requested)
    {
        var created = await Services.GetRequiredService<PersistResourceConnectionCreation>()(
            new CreateResourceConnectionCommand(
                Data.TenantId,
                name,
                sourceType,
                sourceId,
                SeaweedFSResourceDeployment.ResourceType,
                (await InstanceAsync(destination)).Id,
                "s3"),
            Data.Actor);
        Assert.True(created.Value is ResourceConnection, created.Value?.ToString());
    }

    private Task<List<ResourceConnection>> ConnectionsAsync() =>
        Connections.Find(FilterDefinition<ResourceConnection>.Empty).ToListAsync();

    private async Task<ResourceDeletionConnections> DeletionAsync() => Assert.IsType<ResourceDeletionConnections>(
        Assert.IsType<GetSeaweedFSServiceDeletionOutcome>(
                (await SendAsync(new GetSeaweedFSServiceDeletionRequest(Requested, Data.TenantId))).Value)
            .Value);

    private async Task<WebService> CreateWebServiceAsync()
    {
        var group = await DbContext.ResourceGroups.Find(item => item.Name == "objects").SingleAsync();
        var request = Data.CreateWebServiceRequest(group.Id);
        var created = (await SendAsync(
            request with { Body = request.Body with { Exposure = WebServiceExposureMode.Private } })).AssertSuccess();
        return await WebServices.Find(item => item.Id == created.WebServiceId).SingleAsync();
    }

    /// <summary>A change of the service resolves its connections again.</summary>
    private async Task ChangeAsync(WebService service, string value)
    {
        var current = await WebServices.Find(item => item.Id == service.Id).SingleAsync();
        var spec = current.Spec.ToDto();
        spec = spec with
        {
            Config = spec.Config with
            {
                EnvironmentVariables = spec.Config.EnvironmentVariables.SetItem("MODE", value),
            },
        };
        (await SendAsync(
            new UpdateWebServiceRequest(
                current.Id,
                new UpdateWebServiceRequestBody(spec, current.Tags, current.Exposure.Mode, current.ActiveRevision),
                current.TenantId,
                Data.User))).AssertSuccess();
    }
}
