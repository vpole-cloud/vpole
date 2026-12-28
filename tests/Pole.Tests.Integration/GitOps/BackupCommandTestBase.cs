// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Backups.Application.Commands;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Outbox.Contracts;
using Pole.Features.Postgres.Domain;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>A database that Git declares, and a Secret of a user with the keys of a bucket.</summary>
public abstract class BackupCommandTestBase(
    MongoReplicaSetFixture fixture
) : ResourceCommandParityTestBase(fixture)
{
    protected const string Group = "postgres-group";
    protected const string Scope = "private-data";
    protected const string Keys = "storage-keys";

    private protected readonly CommandInterruption Interruption = new();
    private protected readonly SecretLeakProbe Leaks = new();
    private protected bool FailEvents;

    private protected IMongoCollection<BackupDestination> Destinations =>
        Fixture.Database.GetCollection<BackupDestination>("BackupDestinations");

    private protected IMongoCollection<BackupPolicy> Policies =>
        Fixture.Database.GetCollection<BackupPolicy>("BackupPolicies");

    private protected IMongoCollection<BackupArchive> Archives =>
        Fixture.Database.GetCollection<BackupArchive>("BackupArchives");

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.AddSingleton(Interruption);
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(CommandInterruptionBehavior<,>));
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(Leaks));
        Decorate<StoreOutboxWrites>(
            services,
            store => (
                session, writes,
                token) => FailEvents && writes.Any(item =>
                item.Event.GetType().Namespace!.StartsWith("Pole.Features.Backups", StringComparison.Ordinal))
                ? throw new InjectedOutboxFailure()
                : store(session, writes, token));
    }

    private protected static void Decorate<T>(IServiceCollection services, Func<T, T> decorate)
        where T : class
    {
        var registered = services.Last(item => item.ServiceType == typeof(T));
        services.Add(
            ServiceDescriptor.Describe(
                typeof(T),
                provider => decorate(
                    (T)(registered.ImplementationInstance ?? registered.ImplementationFactory!(provider))),
                registered.Lifetime));
    }

    private protected async Task<PostgresCluster> PrepareAsync()
    {
        await SeedPostgresPlanningCatalog();
        var database = await InitializePostgres();
        await SupplyKeysAsync(Keys);
        return database;
    }

    private protected async Task SupplyKeysAsync(
        string secret,
        string group = Group,
        string? scope = Scope) => Assert.IsType<SecretSaved>(
        Assert.IsType<SecretCommandOutcome>(
                (await SendAsync(
                    new CreateSecret(
                        Data.TenantId,
                        secret,
                        group,
                        "",
                        ["access", "secret"],
                        new SecretValues(
                            new Dictionary<string, string>
                            {
                                ["access"] = SecretLeakProbe.Marker, ["secret"] = SecretLeakProbe.Marker,
                            }),
                        scope))).Value)
            .Value);

    private protected Task<Secret> SecretAsync(string name = Keys) =>
        Secrets.Find(item => item.Name == name).SingleAsync();

    private protected Task<BackupDestination> DestinationAsync(string name) =>
        Destinations.Find(item => item.Name == name).SingleAsync();

    private protected Task<BackupPolicy> PolicyAsync(string name) =>
        Policies.Find(item => item.Name == name).SingleAsync();

    private protected CreateBackupDestination Storage(string name = Requested) => new(
        Data.TenantId,
        name,
        Group,
        "https://storage.example",
        "tenant-db",
        "copies",
        new BackupStorageCredentials(Keys, "access", "secret"),
        Scope);

    private protected static ConfigureBackupDestination Same(CreateBackupDestination created) => new(
        created.TenantId,
        created.Name,
        created.Endpoint,
        created.Bucket,
        created.Prefix,
        created.Credentials);

    private protected CreateBackupPolicy Backups(string destination = Requested, string name = Requested) => new(
        Data.TenantId,
        name,
        new ResourceReference("PostgresCluster", "database"),
        destination,
        "0 2 * * *",
        7);

    private protected static ConfigureBackupPolicy Same(CreateBackupPolicy created) => new(
        created.TenantId,
        created.Name,
        created.Destination,
        created.Schedule,
        created.RetentionDays,
        created.Suspended);

    private protected static ManifestFile StorageManifest(string name = Declared) => new(
        $"{name}.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: BackupDestination
          metadata: { name: {{name}} }
          spec:
            resourceGroup: {{Group}}
            isolationScope: {{Scope}}
            endpoint: https://storage.example
            bucket: tenant-db
            prefix: copies
            credentials: { secret: {{Keys}}, accessKeyIdKey: access, secretAccessKeyKey: secret }
          ---
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: SecretBinding
          metadata: { name: {{name}}-access }
          spec:
            secret: {{Keys}}
            consumer: { kind: BackupDestination, name: {{name}} }
            usage: BackupStorage
            keyMappings: { access: access, secret: secret }
          """);

    private protected static ManifestFile PolicyManifest(string destination = Declared, int retentionDays = 7) => new(
        "policy.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: BackupPolicy
          metadata: { name: {{Declared}} }
          spec:
            service: { kind: PostgresCluster, name: database }
            destination: {{destination}}
            schedule: "0 2 * * *"
            retentionDays: {{retentionDays}}
          """);

    private protected async Task ApplyAsync(params ManifestFile[] files)
    {
        var result = await Apply([.. PostgresSnapshot(), .. files]);
        if (result.Status == RepositoryPipelineStatus.ConfigurationApplied)
            return;
        var receipts = await Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>()
            .Find(item => item.RunId == result.Context!.RunId)
            .ToListAsync();
        Assert.Fail($"{result.Status}: {string.Join(", ", receipts.Select(item => $"{item.Kind} {item.Blocker}"))}");
    }

    /// <summary>The plan that the console shows before the source gets the given files.</summary>
    private protected async Task<GitOperationPreview> PlanAsync(params ManifestFile[] files)
    {
        var owner = (await Services.GetRequiredService<GitRepositorySources>()
            .LoadAsync(Data.TenantId, source, default))!;
        repository.Publish(owner.Repository.ExternalRepositoryId, [.. PostgresSnapshot(), .. files], "planned");
        var plan = await Services.GetRequiredService<GitLifecyclePreviews>()
            .CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    owner.Revision,
                    new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove)),
                default);
        return Assert.IsType<GitOperationPreview>(plan.Value);
    }

    private protected static BackupSaved Saved(MediatorResult<BackupCommandOutcome> result)
    {
        if (result.Value is PipelineRejected rejected)
            Assert.Fail($"The pipeline refused the command: {rejected.Reason}");
        var outcome = Assert.IsType<BackupCommandOutcome>(result.Value);
        if (outcome.Value is BackupCommandError error)
            Assert.Fail($"The command was refused: {error.Value}");
        return Assert.IsType<BackupSaved>(outcome.Value);
    }

    private protected static object Refused(MediatorResult<BackupCommandOutcome> result) => Assert
        .IsType<BackupCommandError>(Assert.IsType<BackupCommandOutcome>(result.Value).Value)
        .Value!;

    private protected static IMediatorRejection Rejection(MediatorResult<BackupCommandOutcome> result) =>
        Assert.IsType<PipelineRejected>(result.Value).Reason;

    /// <summary>Work without a user and without a role. Only the IDs that its command carries say what it may use.</summary>
    private protected sealed record Automation : AutomationActor
    {
        public override bool Covers(ResourceCommandTarget target) => true;
    }
}
