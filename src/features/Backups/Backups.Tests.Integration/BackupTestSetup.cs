// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.Backups.Application;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Contracts;
using Pole.Features.Backups.Domain;
using Pole.Features.Backups.Events;
using Pole.Features.Backups.Migrations;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Primitives;
using Pole.Features.StorageProfiles.Application.Discovery;
using Pole.Features.StorageProfiles.Domain;
using Pole.Features.StorageProfiles.Primitives;
using Pole.Platform.Hosting;
using Pole.Testing;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.Backups.Tests.Integration;

internal sealed class BackupTestSetup(
    MongoReplicaSetFixture mongo
)
{
    internal const string Group = "backup-tests";
    internal const string Secret = "storage";

    /// <summary>The user of direct write calls, which bypass the API.</summary>
    internal static AuditActor Actor { get; } = new AuditUserActor("user-backup", "backup@example.com");

    /// <summary>An archived placement whose profiles exist only as the archive describes them.</summary>
    internal static ArchivePlacement Placement(string? deploymentTargetId = null) => new(
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        deploymentTargetId ?? TestPlatformDefaults.DeploymentTargetId,
        ObjectId.GenerateNewId().ToString(),
        "namespace",
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        new(ObjectId.GenerateNewId().ToString(), "Disk", "SSD", "Standard"),
        new(ObjectId.GenerateNewId().ToString(), "Database", 250, 256));

    internal async Task SeedSourceAsync(
        IServiceProvider services,
        BackupDestinationInput input,
        ResourceTypeId type,
        string id,
        string deploymentId)
    {
        const string target = TestPlatformDefaults.DeploymentTargetId;
        const string tenant = TestPlatformDefaults.TenantId;
        var computeId = ObjectId.GenerateNewId().ToString();
        var storageId = ObjectId.GenerateNewId().ToString();
        var compute = ComputeProfileFactory.Create(
            "database-" + computeId,
            "Database",
            "Source workload only",
            ComputeProfileResourceRequirements.Create(
                ComputeProfileResourceQuantity.Create(250, 256),
                ComputeProfileResourceQuantity.Create(500, 512)),
            ComputeArchitecture.Any,
            [],
            [type],
            AllTenantsComputeProfileAccess.Create(),
            [ComputeProfileTargetMapping.Create(target)],
            true,
            false,
            new ComputeProfileFactory.CreateOptions(computeId, DateTime.UtcNow));
        await mongo.Database.GetCollection<ComputeProfile>("ComputeProfiles").InsertOneAsync(compute);
        var storage = StorageProfileFactory.Create(
            "disk-" + storageId,
            "Disk",
            "Database storage",
            StorageMediaType.SSD,
            StoragePerformanceTier.Standard,
            true,
            false,
            [StorageProfileTargetMapping.Create(target, "standard")],
            [type],
            StorageProfileTenantAccess.Create(StorageProfileTenantAccessMode.AllTenants, []),
            StorageProfileSizeLimits.Create(1, 100),
            StorageProfileFactory.DefaultOptions with { Id = storageId });
        await mongo.Database.GetCollection<StorageProfile>("StorageProfiles").InsertOneAsync(storage);
        await services.GetRequiredService<MongoRunTransaction>()
            .InvokeOutcomeAsync<bool>(async (tx, ct) =>
            {
                var registration = await services.GetRequiredService<IResourceRegistrar>()
                    .RegisterAsync(
                        new(tenant, input.ResourceGroupId, new(type, id, TestBackupSource.NameOf(id))),
                        tx.Session,
                        ct);
                Assert.IsType<RegisteredResource>(registration.Value);
                var placement = await services.GetRequiredService<CreateResourceDeployment>()(
                    new(
                        deploymentId,
                        tenant,
                        type,
                        id,
                        input.ResourceGroupId,
                        input.IsolationScopeId,
                        new(target, 1, null),
                        new(
                            computeId,
                            target,
                            "Database",
                            new(250, 256),
                            new(500, 512),
                            ComputeArchitecture.Any,
                            [],
                            [],
                            [],
                            [],
                            [],
                            null),
                        new(storageId, "standard"),
                        ResourcePlacementCapability.SingleTarget,
                        StorageSizeGb: 10),
                    tx.Session,
                    ct);
                Assert.IsType<PlacementSummaryDto>(placement.Value);
                return tx.Commit(true);
            });
    }

    internal async Task<FeatureTestHost> StartAsync(
        bool failDestination = false,
        bool failOperation = false,
        bool failPolicy = false,
        Func<bool>? failHistoryContinuation = null,
        IGitOwnership? ownership = null,
        SecretLeakProbe? leaks = null)
    {
        var host = await FeatureTestHost.StartAsync(
            new ConfigurationBuilder().Build(),
            typeof(BackupsFeature).Assembly,
            typeof(BackupConfigurationChangedEvent).Assembly,
            (services, _) => services.AddBackupsFeature().AddResourceConnectionsFeature(),
            endpoints => endpoints.MapBackupsEndpoints(),
            configureServices: services =>
            {
                if (leaks is not null)
                    services.AddLogging(builder =>
                        builder.AddProvider(leaks).AddFilter<SecretLeakProbe>(null, LogLevel.Trace));
                services.AddTestDeploymentTargets();
                services.AddSingleton<DiscoverKubernetesStorageClassNames>(
                    new TestStorageDiscoveryService("standard").GetStorageClassNamesAsync);
                // The feature host has no Kubernetes cluster. Simulate only reconciliation of its Secret projection.
                services.AddSingleton<EnsureConsumerSecretProjections>(_ => (request, _) => Task.FromResult(
                    new EnsureConsumerSecretProjectionsOutcome(
                        new ConsumerSecretProjectionKeys(
                        [
                            .. request.References.Select(key => new ConsumerSecretProjectionKey(
                                key.SecretId,
                                key.Key,
                                "storage-credentials",
                                key.Key,
                                1))
                        ]))));
                services.AddSingleton<TestBackupProvider>();
                // Production registers each backup source type with its own feature's locator. The test source type
                // has no feature, so the resource registry places it.
                services.AddResourceGroupLocator<TestBackupSource, TestBackupSourceLocator>(
                    TestBackupSource.NotFound,
                    new NamedResourceType(
                        TestBackupSource.Type,
                        BackupsPermissions.Read,
                        BackupsPermissions.Write,
                        TestBackupSource.Kind));
                services.AddSingleton<IBackupProvider>(sp => sp.GetRequiredService<TestBackupProvider>());
                // Creating a placement compares its capability with the registered one. No test reconciles the source.
                services.AddSingleton(
                    ResourceDeploymentAdapterDescriptor.Create<UnusedSourceAdapter>(
                        ResourceTypeId.Create(TestBackupSource.Type),
                        ResourcePlacementCapability.SingleTarget));
                services.AddSingleton(
                    new SecretDeclarationConsumer(
                        "IndependentArchiveReader",
                        ResourceTypeId.Create("tests/archive-reader"),
                        SecretBindingUsage.BackupStorage,
                        SecretConsumerProjectionPolicy.DeclaredPurposeForAllDeployments,
                        SecretConsumerPlacementRequirement.AllowBeforePlacement,
                        SecretConsumerValueAccess.GrantedKeys));
                if (ownership is not null)
                    services.Replace(ServiceDescriptor.Scoped<IGitOwnership>(_ => ownership));
                services.AddSingleton(mongo.Client);
                services.AddSingleton(mongo.Database);
                services.AddFeatureMigrations("pole.backups", typeof(BackupsIndexesMigration).Assembly);
                if (failDestination || failOperation || failPolicy || failHistoryContinuation is not null)
                {
                    services.RemoveAll<StoreOutboxWrites>();
                    services.AddSingleton<StoreOutboxWrites>(_ => async (
                        session, writes,
                        ct) =>
                    {
                        await mongo.StoreOutboxWrites(session, writes, ct);
                        if (writes.Any(w => failDestination && w.Event is BackupConfigurationChangedEvent ||
                                failOperation && w.Event is BackupOperationWorkRequestedEvent ||
                                failPolicy && w.Event is BackupPolicyWorkRequestedEvent ||
                                failHistoryContinuation?.Invoke() == true &&
                                w.Event is BackupHistoryWorkRequestedEvent))
                            throw new InvalidOperationException("Injected transactional outbox failure.");
                    });
                }
            });
        await host.SeedTenantAsync();
        return host;
    }

    internal static HttpClient Client(FeatureTestHost host, string tenant)
    {
        var client = host.GetClient();
        client.DefaultRequestHeaders.Add(FeatureTestAuthentication.UserHeader, TestPlatformDefaults.UserId);
        client.DefaultRequestHeaders.Add(TenantHeaders.TenantId, tenant);
        return client;
    }

    internal static async Task<BackupDestinationInput> StorageAsync(HttpClient client)
    {
        using var groupResponse = await client.PostAsJsonAsync(
            "/api/v1/resource-groups/",
            new { name = Group, description = "", tags = Array.Empty<string>() });
        groupResponse.EnsureSuccessStatusCode();
        var group = await groupResponse.Content.ReadFromJsonAsync<JsonElement>();
        var groupId = group.GetProperty("id").GetString()!;
        var scope = group.GetProperty("defaultIsolationScopeId").GetString()!;
        using var secretResponse = await client.PostAsJsonAsync(
            "/api/v1/secrets/",
            new
            {
                resourceGroup = Group, name = Secret, purpose = "Backup credentials",
                values = new { id = "catalog-id", key = "catalog-private-value" }
            });
        secretResponse.EnsureSuccessStatusCode();
        var secret = await secretResponse.Content.ReadFromJsonAsync<JsonElement>();
        return new(
            "snapshots",
            groupId,
            scope,
            "https://storage.example",
            "service-backups",
            "",
            secret.GetProperty("id").GetString()!,
            "id",
            "key");
    }

    private sealed class UnusedSourceAdapter : IResourceDeploymentAdapter
    {
        public Task<ResourceDeploymentAdapterResult> ApplyAsync(
            ResourceDeploymentReconciliationContext context,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ResourceDeploymentAdapterResult> DeleteAsync(
            ResourceDeploymentReconciliationContext context,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
