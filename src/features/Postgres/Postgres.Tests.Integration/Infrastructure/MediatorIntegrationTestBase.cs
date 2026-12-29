// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.FSharp.Core;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Domain;
using Pole.Features.Audit.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Backups.Contracts;
using Pole.Database;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Postgres.Application;
using Pole.Features.Postgres.Application.Endpoints;
using Pole.Features.Postgres.Events;
using Pole.Features.Postgres.Migrations;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.StorageProfiles.Application.Discovery;
using Pole.Features.Tenants.Testing;
using Pole.Mediator;
using Pole.Platform.Hosting;
using Xunit;

namespace Pole.Features.Postgres.Tests.Integration.Infrastructure;

[Collection(IntegrationTestCollection.Name)]
public abstract class MediatorIntegrationTestBase(
    MongoReplicaSetFixture fixture
) : IAsyncLifetime
{
    private readonly TestEncryptionSettings _encryption = new();
    private IServiceScope? _scope;
    private ServiceProvider? _serviceProvider;

    protected MongoReplicaSetFixture Fixture { get; } = fixture;
    protected PostgresTestStore DbContext { get; private set; } = null!;
    protected IMediator Mediator => _scope!.ServiceProvider.GetRequiredService<IMediator>();
    protected IServiceProvider Services => _scope!.ServiceProvider;

    public virtual async Task InitializeAsync()
    {
        await Fixture.ResetDatabaseAsync();
        DbContext = new PostgresTestStore(Fixture.Client, Fixture.Database);

        var configuration = new ConfigurationBuilder().AddConfiguration(_encryption.Configuration)
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["kubernetes:NamespaceNamePrefix"] = "test",
                })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(Fixture.Client);
        services.AddSingleton(Fixture.Database);
        services.AddSingleton<MongoRunTransaction>();
        var storageDiscovery = new TestStorageDiscoveryService("standard", "fast", "bulk");
        services.AddSingleton(storageDiscovery);
        services.AddSingleton<DiscoverKubernetesStorageClasses>(storageDiscovery.GetStorageClassesAsync);
        services.AddSingleton<DiscoverKubernetesStorageClassNames>(storageDiscovery.GetStorageClassNamesAsync);
        services.AddSingleton<DiscoverKubernetesPersistentVolumes>(storageDiscovery.GetPersistentVolumesAsync);
        services.AddSingleton<DiscoverKubernetesPersistentVolumeClaims>(
            storageDiscovery.GetPersistentVolumeClaimsAsync);
        services.AddPolePlatform(
            configuration,
            [typeof(PostgresClusterEndpoints).Assembly],
            [typeof(PostgresClusterCreatedEvent).Assembly],
            []);
        services.AddPostgresFeature(configuration);
        services.AddAuditFeature(configuration);
        services.AddSingleton<RecordRestoreTargetCreation>((
            _, _,
            _) => Task.FromResult(RestoreTargetCreationDecision.OperationUnavailable));
        services.AddFeatureMigrations("pole.postgres", typeof(PostgresNameIndexesMigration).Assembly);
        services.AddResourceConnectionsFeature();
        services.AddTestDeploymentTargets();
        services.AddUnavailableSourceBuildTargets();
        ReplaceTenantAuthorizationWithFake(services);
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider(validateScopes: true);
        await _serviceProvider.InitializePolePlatformAsync();

        await DbContext.StorageProfiles.InsertOneAsync(PostgresTestData.SeedStorageProfile());
        await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .InsertOneAsync(PostgresTestData.SeedComputeProfile());
        await new TenantTestData(Fixture.Database).CreateAsync("Test tenant", PostgresTestData.TenantId);
        _scope = _serviceProvider.CreateScope();
        SignIn(Services);
    }

    /// <summary>The handlers run as the signed-in user that the HTTP middleware would establish.</summary>
    private static void SignIn(IServiceProvider services) => services.GetRequiredService<ActorContext>()
        .Establish(
            new UserActor(PostgresTestData.User.UserId, PostgresTestData.User.Email, IsPlatformAdministrator: false));

    /// <summary>
    ///     Sends a command in a scope of its own, as every HTTP request does. Tests send commands at the same time, and
    ///     the authorized names of a scope belong to one request.
    /// </summary>
    private async Task<MediatorResult<PostgresCommandOutcome>> SendAsync(
        IMediatorRequest<PostgresCommandOutcome> command)
    {
        await using var scope = _serviceProvider!.CreateAsyncScope();
        SignIn(scope.ServiceProvider);
        return await scope.ServiceProvider.GetRequiredService<IMediator>().Send(command);
    }

    public virtual Task DisposeAsync()
    {
        _scope?.Dispose();
        _serviceProvider?.Dispose();
        _encryption.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>A user's change of the version that they read. What is left out stays as it is.</summary>
    protected async Task<MediatorResult<PostgresCommandOutcome>> ChangeAsync(
        string id,
        long revision,
        int? instances = null,
        int? storage = null,
        string? compute = null,
        PostgresReplicationMode? mode = null) => await SendAsync(
        new ConfigurePostgres(
            PostgresTestData.TenantId,
            await NameAsync(id),
            instances is { } count ? FSharpOption<int>.Some(count) : null,
            storage is { } size ? FSharpOption<int>.Some(size) : null,
            mode is { } replication ? FSharpOption<PostgresReplicationMode>.Some(replication) : null,
            compute is null ? null : FSharpOption<string>.Some(compute),
            FSharpOption<ImmutableHashSet<ResourceVersion>>.Some([new ResourceVersion(id, revision)]),
            null));

    protected async Task<MediatorResult<PostgresCommandOutcome>> DeleteAsync(string id) => await SendAsync(
        new DeletePostgres(PostgresTestData.TenantId, await NameAsync(id), null, null, null));

    private Task<string> NameAsync(string id) =>
        DbContext.Postgres.Find(item => item.Id == id).Project(item => item.Name).SingleAsync();

    protected virtual void ConfigureServices(IServiceCollection services)
    {
    }

    private static void ReplaceTenantAuthorizationWithFake(IServiceCollection services)
    {
        var descriptor = services.SingleOrDefault(d =>
            d.ServiceType == typeof(IPipelineBehavior<,>) &&
            d.ImplementationType == typeof(TenantAuthorizationBehavior<,>));
        if (descriptor is not null)
            services.Remove(descriptor);
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(FakeAuthBehaviour<,>));
    }
}
