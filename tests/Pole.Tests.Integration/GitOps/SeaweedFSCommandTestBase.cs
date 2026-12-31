// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceConnections;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>What the tests of the SeaweedFS commands create, as a user and as a declaration.</summary>
public abstract class SeaweedFSCommandTestBase(
    MongoReplicaSetFixture fixture
) : ResourceCommandParityTestBase(fixture)
{
    protected const string Metadata = "shared-ha";

    private protected override ComparedResource Resource { get; } = new(
        "SeaweedFSService",
        "SeaweedFS",
        "pole.seaweedfs/",
        "pole/seaweedfs.");

    private protected Task<SeaweedFSService> InstanceAsync(string name) =>
        SeaweedFSInstances.Find(item => item.Name == name).SingleAsync();

    private protected async Task<string[]> ClaimedClustersAsync() =>
    [
        .. (await Fixture.Database
            .GetCollection<PostgresManagedDatabase>("PostgresManagedDatabases")
            .Find(FilterDefinition<PostgresManagedDatabase>.Empty)
            .ToListAsync()).Select(claim => claim.ClusterId),
    ];

    /// <summary>The administrator key without its encrypted versions, and the claimed database with its key.</summary>
    private protected override async Task<IReadOnlyList<OwnedDocument>> OwnedDocumentsAsync(BsonDocument resource)
    {
        List<OwnedDocument> owned = [await SecretAsync("admin-key", resource["AdminSecretId"])];
        if (await Fixture.Database
                .GetCollection<BsonDocument>("PostgresManagedDatabases")
                .Find(new BsonDocument("Owner.ResourceId", resource["_id"].ToString()))
                .SingleOrDefaultAsync() is { } claim)
        {
            owned.Add(new OwnedDocument("claim", claim));
            owned.Add(await SecretAsync("database-key", claim["CredentialId"]));
        }

        return owned;
    }

    /// <summary>Features store the ID of a secret as text or as an ObjectId.</summary>
    private async Task<OwnedDocument> SecretAsync(string label, BsonValue id)
    {
        var ids = new BsonArray { id.ToString(), ObjectId.Parse(id.ToString()) };
        var secret = await Fixture.Database
            .GetCollection<BsonDocument>("Secrets")
            .Find(new BsonDocument("_id", new BsonDocument("$in", ids)))
            .SingleAsync();
        return new OwnedDocument(label, secret, secret["Management"]["BindingId"].ToString());
    }

    private protected CreateSeaweedFS Creation(
        SeaweedFSMode mode = SeaweedFSMode.SingleNode,
        string? metadata = null,
        string name = Requested) => new(
        Data.TenantId,
        name,
        "objects",
        mode,
        new SeaweedFSStorageSpec(10, "seaweedfs-storage"),
        ["production", "media"],
        new SeaweedFSPlacementSpec(NamedCatalogTestData.ProfileName),
        metadata);

    private protected static ManifestFile[] Declaration(
        SeaweedFSMode mode = SeaweedFSMode.SingleNode,
        string? metadata = null,
        string? tag = null) => SeaweedFSSnapshot(metadata, mode.ToString())
        .Select(file => file with
        {
            Content = file.Content
                .Replace("name: media\n", $"name: {Declared}\n", StringComparison.Ordinal)
                .Replace("[production, media]", tag is null ? "[production, media]" : $"[{tag}]"),
        })
        .ToArray();

    /// <summary>The group that both instances use, without the instance.</summary>
    private protected async Task ApplyGroupsAsync()
    {
        var groups = SeaweedFSSnapshot()
            .Select(file => file with
            {
                Content = file.Content[(file.Content.IndexOf("---", StringComparison.Ordinal) + 4)..]
            })
            .ToArray();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(groups, commit: "groups")).Status);
    }

    private protected Task ConnectAsync(
        string name,
        ResourceReference source,
        string destination = Requested) => Services.ConnectAsync(
        Data,
        name,
        source,
        new ResourceReference("SeaweedFSService", destination),
        "s3");

    private protected Task<List<ResourceConnection>> ConnectionsAsync() =>
        Connections.Find(FilterDefinition<ResourceConnection>.Empty).ToListAsync();

    private protected async Task<WebService> CreateWebServiceAsync(
        string name = "web-api",
        string groupName = "objects")
    {
        var group = await DbContext.ResourceGroups.Find(item => item.Name == groupName).SingleAsync();
        var request = Data.CreateWebServiceRequest(group.Name, name);
        var created = (await SendAsync(
                (request with { Body = request.Body with { Exposure = WebServiceExposureMode.Private } }).ToCommand()))
            .AssertSuccess();
        return await WebServices.Find(item => item.Id == created.WebServiceId).SingleAsync();
    }

    /// <summary>A web service that is connected to the instance of the user.</summary>
    private protected async Task<WebService> ConnectedServiceAsync()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        var service = await CreateWebServiceAsync();
        await ConnectAsync("objects", new ResourceReference("WebService", service.Name));
        return service;
    }

    private protected async Task DeleteInstanceAsync()
    {
        var deletion = Assert.IsType<ResourceDeletionConnections>(
            Assert.IsType<GetSeaweedFSServiceDeletionOutcome>(
                    (await SendAsync(new GetSeaweedFSServiceDeletionRequest(Requested, Data.TenantId))).Value)
                .Value);
        Saved(
            await SendAsync(
                new DeleteSeaweedFS(Data.TenantId, Requested, ConfirmedConnections: deletion.Confirmation)));
    }

    private protected async Task<LostResourceConnections> RestoreInstanceAsync(
        ResourceGroupRoles? groups = null,
        string name = Requested)
    {
        var restored = await SendAsync(new RestoreSeaweedFS(Data.TenantId, name), groups);
        Saved(restored);
        return Assert.IsType<SeaweedFSSaved>(((SeaweedFSCommandOutcome)restored.Value!).Value).LostConnections!;
    }

    /// <summary>A change of the service resolves its connections again.</summary>
    private protected Task ChangeAsync(WebService service, string value) => ChangeAsync(
        service,
        spec => spec with
        {
            Config = spec.Config with
            {
                EnvironmentVariables = spec.Config.EnvironmentVariables.SetItem("MODE", value),
            },
        });

    private protected async Task ChangeAsync(WebService service, Func<WebServiceSpecDto, WebServiceSpecDto> change)
    {
        var current = await WebServices.Find(item => item.Id == service.Id).SingleAsync();
        (await SendAsync(
            Data.UpdateWebService(
                current.Name,
                change(current.Spec.ToDto()),
                exposure: current.Exposure.Mode,
                tags: current.Tags,
                seen: current))).AssertSuccess();
    }

    private protected static void Saved(MediatorResult<SeaweedFSCommandOutcome> result)
    {
        if (Assert.IsType<SeaweedFSCommandOutcome>(result.Value).Value is SeaweedFSCommandError error)
            Assert.Fail($"The command was refused: {error.Value}");
    }

    private protected static object Refused(MediatorResult<SeaweedFSCommandOutcome> result) => Assert
        .IsType<SeaweedFSCommandError>(Assert.IsType<SeaweedFSCommandOutcome>(result.Value).Value)
        .Value!;
}
