// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Application;
using Pole.Features.Audit.Contracts;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Contracts;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceConnections.Application.Endpoints;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Testing;
using Pole.Features.SeaweedFS.Application;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Lifecycle;
using Pole.Features.SeaweedFS.Events;
using Pole.Features.SeaweedFS.Migrations;
using Pole.Features.Secrets.Contracts;
using Pole.Features.StorageProfiles.Application.Discovery;
using Pole.Features.StorageProfiles.Domain;
using Pole.Mediator;
using Pole.Multitenancy.Primitives;
using Pole.Platform.Hosting;
using Pole.Testing;

namespace Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;

public sealed class SeaweedFSTestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Reset() => Now = DateTimeOffset.UtcNow;
}

/// <summary>A shared host over one migrated database with immutable compute and storage catalogs.</summary>
public sealed class SeaweedFSTestHost : IAsyncDisposable
{
    private readonly FeatureTestHost _host;

    private SeaweedFSTestHost(
        FeatureTestHost host,
        IMongoDatabase database,
        SeaweedFSTestClock clock,
        SeaweedFSTestFakes fakes) => (_host, Database, Clock, Fakes) = (host, database, clock, fakes);

    public IMongoDatabase Database { get; }
    public SeaweedFSTestClock Clock { get; }
    public SeaweedFSTestFakes Fakes { get; }
    public IServiceProvider Services => _host.Services;

    public HttpClient GetClient() => _host.GetClient();

    public Task SeedTenantAsync(string tenantId, string userId) => _host.SeedTenantAsync(tenantId, userId);

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    public async Task<SeaweedFSTestCase> CreateCaseAsync()
    {
        Clock.Reset();
        var tenantId = ObjectId.GenerateNewId().ToString();
        var userId = "user-" + tenantId;
        await SeedTenantAsync(tenantId, userId);
        var group = await new ResourceGroupTestData(Database).SeedAsync(SeaweedFSTestData.SeedResourceGroup(tenantId));
        return new SeaweedFSTestCase(this, tenantId, userId, group);
    }

    public static async Task<SeaweedFSTestHost> StartAsync(IMongoClient client, string databaseName)
    {
        var database = client.GetDatabase(databaseName);
        var clock = new SeaweedFSTestClock();
        var fakes = new SeaweedFSTestFakes();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["SeaweedFS:DeletionRetention"] = "00:00:01" })
            .Build();
        var host = await FeatureTestHost.StartAsync(
            configuration,
            typeof(SeaweedFSFeatureRegistration).Assembly,
            typeof(SeaweedFSServiceCreatedEvent).Assembly,
            (services, configuration) => services.AddSeaweedFSFeature()
                .AddResourceConnectionsFeature()
                .AddAuditFeature(configuration),
            endpoints =>
            {
                endpoints.MapSeaweedFSEndpoints();
                endpoints.MapGroup("/resource-connections").MapGetResourceConnectionEndpointsEndpoint();
            },
            null,
            services =>
            {
                services.AddFeatureMigrations("pole.seaweedfs", typeof(SeaweedFSSchemaMigration).Assembly);
                services
                    .AddScoped<IMediatorOutcomeHandler<GetResourceConnectionEndpointsRequest,
                        GetResourceConnectionEndpointsOutcome>, GetResourceConnectionEndpointsHandler>();
                services
                    .AddScoped<IValidator<GetResourceConnectionEndpointsRequest>,
                        GetResourceConnectionEndpointsValidator>();
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton(client);
                services.AddSingleton(database);
                services.AddScoped<EnsureRuntimeCellIngressBaseline>(_ => (_, _) =>
                    Task.FromResult<EnsureRuntimeCellIngressBaselineOutcome>(new RuntimeCellIngressBaselineReady()));
                services.AddTestDeploymentTargets();
                var storage = new TestStorageDiscoveryService("standard");
                services.AddSingleton<DiscoverKubernetesStorageClasses>(storage.GetStorageClassesAsync);
                services.AddSingleton<DiscoverKubernetesStorageClassNames>(storage.GetStorageClassNamesAsync);
                services.AddSingleton<DiscoverKubernetesPersistentVolumes>(storage.GetPersistentVolumesAsync);
                services.AddSingleton<DiscoverKubernetesPersistentVolumeClaims>(storage.GetPersistentVolumeClaimsAsync);
                AddTenantFakes(services, fakes);
            });
        try
        {
            await database.GetCollection<StorageProfile>("StorageProfiles")
                .InsertOneAsync(SeaweedFSTestData.SeedStorageProfile());
            await database.GetCollection<ComputeProfile>("ComputeProfiles")
                .InsertOneAsync(SeaweedFSTestData.SeedComputeProfile());
            return new SeaweedFSTestHost(host, database, clock, fakes);
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private static void AddTenantFakes(IServiceCollection services, SeaweedFSTestFakes fakes)
    {
        // The fake claim stands in for the PostgreSQL feature, so its cluster target is a stand-in too: every
        // cluster ID is in the tenant and needs the same permissions as production's pole/postgresql type.
        services.AddTenantPermissions(MetadataPostgres.Permissions)
            .AddResourceGroupLocator<MetadataPostgres, MetadataPostgresLocator>(
                MetadataPostgres.NotFound,
                new NamedResourceType(PostgresResourceType.Id.Value, MetadataPostgres.Read, MetadataPostgres.Write));
        services.AddScoped<ClaimPostgresManagedDatabase>(_ => (
            request, session,
            ct) => fakes.For(request.TenantId).ClaimMetadata(request, session, ct));
        services.AddScoped<EnsurePostgresManagedDatabase>(_ => (request, ct) =>
            fakes.For(request.TenantId).EnsureMetadata(request, ct));
        services.AddScoped<PurgePostgresManagedDatabase>(_ => (request, ct) =>
            fakes.For(request.TenantId).PurgeMetadata(request, ct));
        services.AddScoped<PurgeSeaweedFSBucketData>(_ => (request, ct) =>
            fakes.For(request.TenantId).PurgeBucket(request, ct));

        var mediator = services.Last(descriptor => descriptor.ServiceType == typeof(IMediator)).ImplementationType!;
        services.AddScoped<IMediator>(provider => new SeaweedFSTestMediator(
            (IMediator)ActivatorUtilities.CreateInstance(provider, mediator),
            fakes));

        Replace<PrepareManagedSecret>(
            services,
            original => (request, ct) => (fakes.For(request.TenantId).PrepareSecret ?? original)(request, ct));
        Replace<CreateBoundManagedSecret>(
            services,
            original => (
                request, session,
                ct) => (fakes.For(request.Prepared.TenantId).CreateSecret ?? original)(request, session, ct));
        Replace<CreateResourceDeployment>(
            services,
            original => (
                request, session,
                ct) => (fakes.For(request.TenantId).CreatePlacement ?? original)(request, session, ct));

        var appendAudit = services.Last(descriptor => descriptor.ServiceType == typeof(AppendTenantAuditRecord));
        services.Add(
            new ServiceDescriptor(
                typeof(AppendTenantAuditRecord),
                provider =>
                {
                    var original = (AppendTenantAuditRecord)appendAudit.ImplementationFactory!(provider);
                    return (AppendTenantAuditRecord)(async (
                        request, session,
                        ct) =>
                    {
                        await original(request, session, ct);
                        if (fakes.Find(request.TenantId)?.FailAuditWrites == true)
                            throw new InvalidOperationException("The audit store is unavailable.");
                    });
                },
                appendAudit.Lifetime));
    }

    private static void Replace<T>(IServiceCollection services, Func<T, T> replacement)
        where T : class
    {
        var original = services.Last(descriptor => descriptor.ServiceType == typeof(T)).ImplementationFactory!;
        services.AddScoped<T>(provider => replacement((T)original(provider)));
    }
}

/// <summary>A metadata PostgreSQL cluster as the SeaweedFS create pipeline targets it.</summary>
internal sealed record MetadataPostgres(
    string Id,
    string TenantId
) : ITenantOwned
{
    public const string Read = "pole/postgres.read";
    public const string Write = "pole/postgres.write";

    public static ResourceNotFoundProblem NotFound { get; } = new(
        "postgres.not-found",
        "PostgreSQL cluster not found",
        "clusterId");

    public static TenantPermissionSet Permissions { get; } = new(
        "pole/postgres",
        [
            new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
        ]);
}

/// <summary>Finds every cluster, by ID and by name, in one group of the caller's tenant.</summary>
internal sealed class MetadataPostgresLocator : IResourceNameLocator<MetadataPostgres>
{
    private static readonly string Group = ObjectId.GenerateNewId().ToString();

    /// <summary>The cluster that every name means.</summary>
    public static readonly string Named = ObjectId.GenerateNewId().ToString();

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => Task.FromResult<string?>(Group);

    public Task<LocatedResource?> LocateByNameAsync(
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken) => Task.FromResult<LocatedResource?>(new LocatedResource(Named, Group));
}
