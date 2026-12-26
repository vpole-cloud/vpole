// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Application;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;
using Pole.Features.Backups.Contracts;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Application;
using Pole.Features.Postgres.Application.Endpoints;
using Pole.Features.Postgres.Events;
using Pole.Features.Postgres.Migrations;
using Pole.Features.Postgres.Tests.Integration.Infrastructure;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.StorageProfiles.Application.Discovery;
using Pole.Features.Tenants.Domain;
using Pole.Platform.Hosting;
using Xunit;

namespace Pole.Features.Postgres.Tests.Integration;

[Collection(IntegrationTestCollection.Name)]
public sealed class PostgresCredentialReadHttpTests(
    MongoReplicaSetFixture fixture
)
{
    private const string Password = "credential-read-password-3e9a";
    private const string Route = "/api/v1/postgres/";

    [Fact]
    public async Task Disclosed_credentials_need_the_permission_are_not_cacheable_and_leave_one_administrators_record()
    {
        var audit = new AuditWriteSwitch();
        await using var host = await StartAsync(audit);
        using var client = await SignedInClientAsync(host);
        var clusterId = await CreateAppliedClusterAsync(client);

        using var viewer = await ViewerClientAsync(host);

        using var refused = await viewer.GetAsync(Route + clusterId + "/connection-string");
        using var response = await client.GetAsync(Route + clusterId + "/connection-string");

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.DoesNotContain(Password, await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore, response.Headers.CacheControl?.ToString());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("postgres", body.RootElement.GetProperty("username").GetString());
        Assert.Equal(Password, body.RootElement.GetProperty("password").GetString());
        Assert.Contains(
            $"Password={Password}",
            body.RootElement.GetProperty("connectionString").GetString(),
            StringComparison.OrdinalIgnoreCase);
        // The refused read leaves no record: this one is the owner's.
        var record = Assert.Single(
            await ReadsAsync(clusterId),
            item => item.ActionId == "pole/postgresql.connection-string-read");
        Assert.Equal(AuditRecordVisibility.Administrators, record.Visibility);
        Assert.Equal(TestPlatformDefaults.UserId, Assert.IsType<UserAuditActorRecord>(record.Actor).UserId);
        Assert.Empty(record.Changes);
    }

    [Fact]
    public async Task A_failed_audit_write_returns_no_credential_and_leaves_no_record()
    {
        var audit = new AuditWriteSwitch();
        await using var host = await StartAsync(audit);
        using var client = await SignedInClientAsync(host);
        var clusterId = await CreateAppliedClusterAsync(client);
        audit.Fail = true;

        using var response = await client.GetAsync(Route + clusterId + "/connection-string");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain(Password, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(await ReadsAsync(clusterId));
    }

    private Task<List<TenantAuditRecord>> ReadsAsync(string clusterId) => fixture.Database
        .GetCollection<TenantAuditRecord>("TenantAuditRecords")
        .Find(item => item.ActionId == "pole/postgresql.connection-string-read" &&
            item.Subjects.Any(subject => subject.Id == clusterId))
        .ToListAsync();

    private async Task<string> CreateAppliedClusterAsync(HttpClient client)
    {
        var store = new PostgresTestStore(fixture.Client, fixture.Database);
        await store.StorageProfiles.InsertOneAsync(PostgresTestData.SeedStorageProfile());
        await fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .InsertOneAsync(PostgresTestData.SeedComputeProfile());
        var group = await store.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        using var created = await client.PostAsJsonAsync(
            Route,
            PostgresTestData.CreatePostgresClusterRequest(group.Id, password: Password).Body);
        Assert.True(created.StatusCode == HttpStatusCode.Accepted, await created.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var clusterId = body.RootElement.GetProperty("id").GetString()!;
        var deployment = await store.ResourceDeployments.Find(item => item.ResourceId == clusterId).SingleAsync();
        await store.MarkAppliedAsync(deployment, "postgres-rw.credential-read.svc.cluster.local");
        return clusterId;
    }

    private static async Task<HttpClient> SignedInClientAsync(FeatureTestHost host)
    {
        await host.SeedTenantAsync();
        var client = host.GetClient();
        client.DefaultRequestHeaders.Add(FeatureTestAuthentication.UserHeader, TestPlatformDefaults.UserId);
        client.DefaultRequestHeaders.Add("X-Pole-Tenant-ID", TestPlatformDefaults.TenantId);
        return client;
    }

    /// <summary>A member who sees the database and may not read its credentials.</summary>
    private async Task<HttpClient> ViewerClientAsync(FeatureTestHost host)
    {
        const string viewerId = "credential-read-viewer";
        await fixture.Database
            .GetCollection<Tenant>("Tenants")
            .UpdateOneAsync(
                item => item.Id == TestPlatformDefaults.TenantId,
                Builders<Tenant>.Update.Push(
                    item => item.Members,
                    TenantFactory.CreateMember(
                        TestPlatformDefaults.TenantId,
                        viewerId,
                        "viewer@example.test",
                        TenantRole.Viewer,
                        isDefault: true)));
        var client = host.GetClient();
        client.DefaultRequestHeaders.Add(FeatureTestAuthentication.UserHeader, viewerId);
        client.DefaultRequestHeaders.Add("X-Pole-Tenant-ID", TestPlatformDefaults.TenantId);
        return client;
    }

    private async Task<FeatureTestHost> StartAsync(AuditWriteSwitch audit)
    {
        await fixture.ResetDatabaseAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Postgres:SupportedVersions:From"] = "16",
                    ["Postgres:SupportedVersions:To"] = "18",
                })
            .Build();
        return await FeatureTestHost.StartAsync(
            configuration,
            typeof(PostgresFeatureRegistration).Assembly,
            typeof(PostgresClusterCreatedEvent).Assembly,
            (services, settings) => services.AddPostgresFeature(settings)
                .AddResourceConnectionsFeature()
                .AddAuditFeature(settings),
            endpoints => endpoints.MapPostgresClusterEndpoints(),
            null,
            services =>
            {
                services.AddFeatureMigrations("pole.postgres", typeof(PostgresNameIndexesMigration).Assembly);
                services.AddSingleton<RecordRestoreTargetCreation>((
                    _, _,
                    _) => Task.FromResult(RestoreTargetCreationDecision.OperationUnavailable));
                services.AddSingleton(fixture.Client);
                services.AddSingleton(fixture.Database);
                services.AddScoped<EnsureRuntimeCellIngressBaseline>(_ => (_, _) =>
                    Task.FromResult<EnsureRuntimeCellIngressBaselineOutcome>(new RuntimeCellIngressBaselineReady()));
                services.AddTestDeploymentTargets();
                var storage = new TestStorageDiscoveryService("standard");
                services.AddSingleton<DiscoverKubernetesStorageClasses>(storage.GetStorageClassesAsync);
                services.AddSingleton<DiscoverKubernetesStorageClassNames>(storage.GetStorageClassNamesAsync);
                services.AddSingleton<DiscoverKubernetesPersistentVolumes>(storage.GetPersistentVolumesAsync);
                services.AddSingleton<DiscoverKubernetesPersistentVolumeClaims>(storage.GetPersistentVolumeClaimsAsync);
                var write = services.Last(item => item.ServiceType == typeof(AppendTenantAuditRecord));
                services.AddSingleton<AppendTenantAuditRecord>(provider =>
                {
                    var inner = (AppendTenantAuditRecord)write.ImplementationFactory!(provider);
                    // A failing write appends the record first, so the test proves the read's transaction rolls
                    // it back rather than that nothing was written.
                    return async (
                        request, session,
                        ct) =>
                    {
                        await inner(request, session, ct);
                        if (audit.Fail)
                            throw new InvalidOperationException("The audit store is unavailable.");
                    };
                });
            });
    }

    private sealed class AuditWriteSwitch
    {
        public bool Fail { get; set; }
    }
}
