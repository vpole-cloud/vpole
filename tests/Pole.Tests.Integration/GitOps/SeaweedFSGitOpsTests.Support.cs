// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.GitOps.Compiler;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

public abstract partial class DeclarativePipelineTestBase
{
    private protected IMongoCollection<SeaweedFSService> SeaweedFSInstances =>
        Fixture.Database.GetCollection<SeaweedFSService>("SeaweedFS");

    private protected Task<SeaweedFSService> LoadSeaweedFSAsync() =>
        SeaweedFSInstances.Find(item => item.TenantId == Data.TenantId).SingleAsync();

    private protected async Task<PostgresCluster> SeedMetadataClusterAsync(
        string name,
        PostgresReplicationMode mode = PostgresReplicationMode.SynchronousHa,
        string groupName = "pg-host")
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup(groupName));
        var cluster = PostgresCluster.Create(
            group.TenantId,
            name,
            group.Id,
            17,
            NamedCatalogTestData.PostgresStorageProfileId,
            new CreatePostgresClusterOptions(
                FSharpOption<string>.Some(ObjectId.GenerateNewId().ToString()),
                3,
                10,
                mode));
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        await Services.GetRequiredService<IMongoCollection<PostgresCluster>>().InsertOneAsync(session, cluster);
        Assert.IsType<RegisteredResource>(
            (await Services.GetRequiredService<IResourceRegistrar>()
                .RegisterAsync(
                    new RegisterResourceRequest(
                        group.TenantId,
                        group.Id,
                        new ResourceRegistrationDescriptor(PostgresResourceDeployment.ResourceType, cluster.Id, name)),
                    session)).Value);
        var placement = ResolvedResourcePlacement.Create(
            ObjectId.GenerateNewId().ToString(),
            TestData.DefaultDeploymentTargetId,
            $"managed-{group.Id}",
            1,
            1,
            ResolvedIngressConfiguration.Create("traefik", "letsencrypt-prod"),
            null,
            ResourceDeploymentTestData.Compute(),
            DateTime.UtcNow);
        await DbContext.ResourceDeployments.InsertOneAsync(
            session,
            ResourceDeploymentFactory.Create(
                group.TenantId,
                PostgresResourceDeployment.ResourceType,
                cluster.Id,
                group.Id,
                group.DefaultIsolationScopeId,
                placement,
                ResourcePlacementCapability.SingleTarget,
                true,
                ResourceDeploymentFactory.DefaultOptions with { FixedReplicas = 3 }));
        await session.CommitTransactionAsync();
        return cluster;
    }

    /// <summary>Deletes the instance as a signed-in user, in the scope of one request.</summary>
    private protected Task<SeaweedFSCommandOutcome> DeleteSeaweedFSAsync(string name) =>
        SendAsUserAsync(new DeleteSeaweedFS(Data.TenantId, name));

    private protected Task<SeaweedFSCommandOutcome> RestoreSeaweedFSAsync(string name) =>
        SendAsUserAsync(new RestoreSeaweedFS(Data.TenantId, name));

    /// <summary>Sends the command as a signed-in user, in the scope of one request.</summary>
    private protected async Task<TOutcome> SendAsUserAsync<TOutcome>(IMediatorRequest<TOutcome> command)
        where TOutcome : notnull
    {
        await using var request = Services.CreateAsyncScope();
        request.ServiceProvider
            .GetRequiredService<ActorContext>()
            .Establish(new UserActor(TestAuditActors.UserId, null, IsPlatformAdministrator: false));
        var sent = await request.ServiceProvider.GetRequiredService<IMediator>()
            .Send(command, CancellationToken.None);
        return Assert.IsType<TOutcome>(sent.Value);
    }

    private protected static ManifestFile[] SeaweedFSSnapshot(
        string? metadata = null,
        string mode = "SingleNode",
        int sizeGb = 10) =>
    [
        new(
            "seaweedfs.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: SeaweedFSService
              metadata:
                name: media
              spec:
                resourceGroup: objects
                placement:
                  deploymentTarget: lab
                  computeProfile: small
                mode: {{mode}}
                storage:
                  sizeGb: {{sizeGb}}
                  profile: seaweedfs-storage
                {{(metadata is null ? "" : $"metadata: {{ postgresCluster: {metadata} }}")}}
                tags: [production, media]
              ---
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: ResourceGroup
              metadata:
                name: objects
              spec:
                description: Object storage
                tags: []
              """),
    ];
}
