// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Microsoft.FSharp.Core;
using Pole.Features.Backups.Domain;
using Pole.Features.Functions.Domain;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Tests.Integration.ResourceDeployments;
using Pole.Workloads;
using Pole.Features.RedisServices.Domain;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Telemetry.Domain;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
///     Stores group-owned resources directly, for read-scope contract and role-matrix tests that need a real
///     resource in a group but none of its runtime state.
/// </summary>
public static class ResourceGroupScopeTestPersistence
{
    public static IMongoCollection<Redis> RedisServices(this IMongoDatabase database) =>
        database.GetCollection<Redis>("RedisServices");

    public static async Task<Redis> InsertRedisAsync(
        this IMongoDatabase database,
        string tenantId,
        string resourceGroupId,
        string name,
        string storageProfileId)
    {
        var redis = RedisFactory.Create(
            tenantId,
            name,
            resourceGroupId,
            new RedisSpec(new Storage(1, storageProfileId)),
            RedisFactory.DefaultCreateOptions);
        await database.RedisServices().InsertOneAsync(redis);
        return redis;
    }

    public static IMongoCollection<FunctionApp> FunctionApps(this IMongoDatabase database) =>
        database.GetCollection<FunctionApp>("FunctionApps");

    /// <summary>A prepared app: no revision, route binding or deployment, so it is visible but not enabled.</summary>
    public static async Task<FunctionApp> InsertPreparedFunctionAppAsync(
        this IMongoDatabase database,
        string tenantId,
        string resourceGroupId,
        string name)
    {
        var app = FunctionAppFactory.CreatePrepared(
            tenantId,
            resourceGroupId,
            new FunctionPlacementIdentity(
                ObjectId.GenerateNewId().ToString(),
                ObjectId.GenerateNewId().ToString(),
                TestData.DefaultDeploymentTargetId),
            name,
            name,
            DateTimeOffset.UtcNow,
            FunctionAppFactory.DefaultCreateOptions);
        await database.FunctionApps().InsertOneAsync(app);
        return app;
    }

    public static IMongoCollection<PostgresCluster> PostgresClusters(this IMongoDatabase database) =>
        database.GetCollection<PostgresCluster>("Postgres");

    /// <summary>An active cluster with the resource deployment its reads require.</summary>
    public static async Task<PostgresCluster> InsertPostgresClusterAsync(
        this MongoTestStore store,
        string tenantId,
        string resourceGroupId,
        string name)
    {
        var cluster = PostgresCluster.Create(
            tenantId,
            name,
            resourceGroupId,
            17,
            ObjectId.GenerateNewId().ToString(),
            new CreatePostgresClusterOptions(
                FSharpOption<string>.Some(ObjectId.GenerateNewId().ToString()),
                1,
                5,
                PostgresReplicationMode.Asynchronous));
        await store.Database.PostgresClusters().InsertOneAsync(cluster);
        await store.InsertResourceDeploymentAsync(
            tenantId,
            ResourceTypeId.Create("pole/postgresql"),
            cluster.Id,
            resourceGroupId);
        return cluster;
    }

    /// <summary>An applied single-target deployment of a resource in its group.</summary>
    public static async Task<ResourceDeployment> InsertResourceDeploymentAsync(
        this MongoTestStore store,
        string tenantId,
        ResourceTypeId resourceType,
        string resourceId,
        string resourceGroupId)
    {
        var deployment = ResourceDeploymentFactory.Create(
            tenantId,
            resourceType,
            resourceId,
            resourceGroupId,
            ObjectId.GenerateNewId().ToString(),
            ResolvedResourcePlacement.Create(
                TestData.DefaultDeploymentTargetId,
                ObjectId.GenerateNewId().ToString(),
                "scope-test-namespace",
                1,
                1,
                ResolvedIngressConfiguration.Create("traefik", "issuer"),
                null,
                ResourceDeploymentTestData.Compute(),
                DateTime.UtcNow),
            ResourcePlacementCapability.SingleTarget,
            runtimeCellReady: true,
            ResourceDeploymentFactory.DefaultOptions with
            {
                Id = ObjectId.GenerateNewId().ToString(),
                CreatedAtUtc = DateTime.UtcNow,
            });
        await store.ResourceDeployments.InsertOneAsync(deployment);
        return deployment;
    }

    public static IMongoCollection<BackupDestination> BackupDestinations(this IMongoDatabase database) =>
        database.GetCollection<BackupDestination>("BackupDestinations");

    public static async Task<BackupDestination> InsertBackupDestinationAsync(
        this MongoTestStore store,
        string tenantId,
        string resourceGroupId,
        string name)
    {
        var destination = BackupDestination.Create(
            ObjectId.GenerateNewId().ToString(),
            tenantId,
            name,
            resourceGroupId,
            ObjectId.GenerateNewId().ToString(),
            new BackupStorage(
                "https://s3.example.test",
                "backups",
                name,
                ObjectId.GenerateNewId().ToString(),
                "access-key",
                "secret-key"));
        await store.Database.BackupDestinations().InsertOneAsync(destination);
        return destination;
    }

    public static IMongoCollection<TelemetryDestination> TelemetryDestinations(this IMongoDatabase database) =>
        database.GetCollection<TelemetryDestination>("TelemetryDestinations");

    public static async Task<TelemetryDestination> InsertTelemetryDestinationAsync(
        this MongoTestStore store,
        string tenantId,
        string resourceGroupId,
        string name)
    {
        var destination = TelemetryDestinationFactory.Create(
            new TelemetryDestinationFactory.Placement(
                tenantId,
                resourceGroupId,
                ObjectId.GenerateNewId().ToString()),
            name,
            ExternalTelemetrySettings.Create(
                "https://otlp.example.test",
                OtlpProtocol.Grpc,
                [],
                new SystemTrustTls()),
            new TelemetryDestinationFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow));
        await store.Database.TelemetryDestinations().InsertOneAsync(destination);
        return destination;
    }

    public static IMongoCollection<BackupPolicy> BackupPolicies(this IMongoDatabase database) =>
        database.GetCollection<BackupPolicy>("BackupPolicies");

    public static IMongoCollection<BackupArchive> BackupArchives(this IMongoDatabase database) =>
        database.GetCollection<BackupArchive>("BackupArchives");

    public static IMongoCollection<BackupOperation> BackupOperations(this IMongoDatabase database) =>
        database.GetCollection<BackupOperation>("BackupOperations");

    /// <summary>A policy, its active archive and one manual operation of that archive, all in one group.</summary>
    public static async Task<(BackupPolicy Policy, BackupArchive Archive, BackupOperation Operation)>
        InsertBackupHistoryAsync(
            this IMongoDatabase database,
            string tenantId,
            string resourceGroupId,
            string name,
            DateTime createdAtUtc)
    {
        var origin = new BackupExecutionOrigin("trace", "correlation");
        var policyId = ObjectId.GenerateNewId().ToString();
        var archiveId = ObjectId.GenerateNewId().ToString();
        var sourceId = ObjectId.GenerateNewId().ToString();
        var archive = BackupArchive.Create(
            archiveId,
            tenantId,
            policyId,
            ObjectId.GenerateNewId().ToString(),
            new BackupArchiveSource("pole/postgresql", sourceId, name, 1, "17", 1, 1),
            new BackupStorage(
                "https://s3.example.test",
                "backups",
                name,
                ObjectId.GenerateNewId().ToString(),
                "id",
                "key"),
            new ArchivePlacement(
                resourceGroupId,
                ObjectId.GenerateNewId().ToString(),
                ObjectId.GenerateNewId().ToString(),
                ObjectId.GenerateNewId().ToString(),
                "namespace",
                ObjectId.GenerateNewId().ToString(),
                ObjectId.GenerateNewId().ToString(),
                new ArchiveStorageProfile(ObjectId.GenerateNewId().ToString(), "Disk", "SSD", "Standard"),
                new ArchiveComputeProfile(ObjectId.GenerateNewId().ToString(), "Small", 250, 256)),
            new BackupHistoryStart(archiveId, origin),
            createdAtUtc);
        var policy = BackupPolicyFactory.Create(
            policyId,
            tenantId,
            resourceGroupId,
            name,
            "pole/postgresql",
            sourceId,
            archive.DestinationId,
            archiveId,
            "0 2 * * *",
            false,
            7,
            origin,
            createdAtUtc);
        var operation = BackupOperation.RequestCopy(
            ObjectId.GenerateNewId().ToString(),
            tenantId,
            resourceGroupId,
            "seed-" + ObjectId.GenerateNewId(),
            policyId,
            archiveId,
            createdAtUtc,
            origin);
        await database.BackupArchives().InsertOneAsync(archive);
        await database.BackupPolicies().InsertOneAsync(policy);
        await database.BackupOperations().InsertOneAsync(operation);
        return (policy, archive, operation);
    }

    public static IMongoCollection<SeaweedFSService> SeaweedFSServices(this IMongoDatabase database) =>
        database.GetCollection<SeaweedFSService>("SeaweedFS");

    public static IMongoCollection<SeaweedFSBucket> SeaweedFSBuckets(this IMongoDatabase database) =>
        database.GetCollection<SeaweedFSBucket>("SeaweedFSBuckets");

    /// <summary>An active single-node instance and one active bucket, without placement or credentials.</summary>
    public static async Task<(SeaweedFSService Service, SeaweedFSBucket Bucket)> InsertSeaweedFSAsync(
        this IMongoDatabase database,
        string tenantId,
        string resourceGroupId,
        string name)
    {
        var service = SeaweedFSFactory.Create(
            tenantId,
            name,
            resourceGroupId,
            new SeaweedFSSpec(
                SeaweedFSMode.SingleNode,
                new SeaweedFSStorage(10, ObjectId.GenerateNewId().ToString()),
                new EmbeddedSeaweedFSMetadata()),
            ImmutableHashSet<string>.Empty,
            ObjectId.GenerateNewId().ToString(),
            new SeaweedFSQuotaCharge(100, 128, 4, 12));
        var bucket = SeaweedFSBucket.Create(tenantId, service.Id, "assets", ObjectId.GenerateNewId().ToString());
        await database.SeaweedFSServices().InsertOneAsync(service);
        await database.SeaweedFSBuckets().InsertOneAsync(bucket);
        return (service, bucket);
    }

    public static IMongoCollection<ResourceConnection> ResourceConnections(this IMongoDatabase database) =>
        database.GetCollection<ResourceConnection>("ResourceConnections");

    /// <summary>A connection from a web service in one group to a resource in another, with one placeholder target.</summary>
    public static async Task<ResourceConnection> InsertResourceConnectionAsync(
        this IMongoDatabase database,
        string tenantId,
        string name,
        string sourceId,
        string sourceGroupId,
        string destinationId,
        string destinationGroupId,
        string destinationType = "pole/redis")
    {
        var connection = ResourceConnectionFactory.Create(
            ObjectId.GenerateNewId().ToString(),
            tenantId,
            name,
            ResourceTypeId.Create("pole/web-service"),
            sourceId,
            sourceGroupId,
            ResourceTypeId.Create(destinationType),
            destinationId,
            destinationGroupId,
            "redis",
            [
                ConnectionTargetSnapshot.Create(
                    "target",
                    ObjectId.GenerateNewId().ToString(),
                    "cell",
                    "namespace",
                    "service",
                    6379,
                    6379,
                    [new ConnectionSourcePlacement(ObjectId.GenerateNewId().ToString(), "cell", "namespace")]),
            ]);
        await database.ResourceConnections().InsertOneAsync(connection);
        return connection;
    }
}
