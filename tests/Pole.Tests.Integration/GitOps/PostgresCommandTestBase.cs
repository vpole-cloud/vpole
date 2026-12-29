// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Application.Credentials;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Primitives;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>What the tests of the PostgreSQL commands create, as a user and as a declaration.</summary>
public abstract class PostgresCommandTestBase(
    MongoReplicaSetFixture fixture
) : ResourceCommandParityTestBase(fixture)
{
    protected const string Group = "postgres-group";
    protected const string Scope = "private-data";
    protected const string Password = "first-password";

    private protected readonly SecretLeakProbe Leaks = new();

    /// <summary>What another request does between the first read of the placement and the transaction.</summary>
    private protected Func<Task>? AfterPlacementRead { get; set; }

    /// <summary>Refuses to apply a placement after everything of the command is written in its transaction.</summary>
    private protected bool RefuseAfterWrites { get; set; }

    private protected override ComparedResource Resource { get; } = new(
        "PostgresCluster",
        "Postgres",
        "pole.postgres/",
        "pole/postgresql.");

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(Leaks));
        var registered = services.Last(item => item.ServiceType == typeof(LoadSinglePlacement)).ImplementationFactory!;
        services.AddScoped<LoadSinglePlacement>(provider => async (request, token) =>
        {
            var placement = await ((LoadSinglePlacement)registered(provider))(request, token);
            if (AfterPlacementRead is { } interrupt)
                await interrupt();
            return placement;
        });
        var apply = services.Last(item => item.ServiceType == typeof(RequestResourceDeploymentSetApply))
            .ImplementationFactory!;
        services.AddScoped<RequestResourceDeploymentSetApply>(provider => async (
            request, session,
            token) =>
        {
            var result = await ((RequestResourceDeploymentSetApply)apply(provider))(request, session, token);
            if (!RefuseAfterWrites)
                return result;
            Assert.IsType<MutatedResourceDeployments>(result.Value);
            return new ResourceDeploymentMutationError(new ResourceDeploymentPlacementUnavailable(request.ResourceId));
        });
    }

    /// <summary>The managed credential and, for a declared cluster, the binding of the Secret with the first password.</summary>
    private protected override async Task<IReadOnlyList<OwnedDocument>> OwnedDocumentsAsync(BsonDocument resource)
    {
        var id = resource["_id"].ToString();
        var credential = await Fixture.Database
            .GetCollection<BsonDocument>("Secrets")
            .Find(new BsonDocument("Management.ResourceId", id))
            .SingleAsync();
        List<OwnedDocument> owned = [new("credential", credential, credential["Management"]["BindingId"].ToString())];
        if ((await ClusterAsync(resource["Name"].AsString)).Provisioning is not ConfiguredPostgresProvisioning
            configured)
            return owned;

        var secret = await Secrets.Find(item => item.Id == configured.Bootstrap.SourceSecretId).SingleAsync();
        owned.AddRange(
            secret.Bindings
                .Where(binding => binding.Consumer.ResourceId == id)
                .Select(binding => new OwnedDocument("binding", new BsonDocument("_id", binding.Id))));
        return owned;
    }

    private protected Task<PostgresCluster> ClusterAsync(string name) =>
        PostgresResources.Find(item => item.Name == name).SingleAsync();

    /// <summary>The group and the scope of all clusters here, and a user's Secret with the first password.</summary>
    private protected async Task PrepareAsync()
    {
        await SeedPostgresPlanningCatalog();
        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply([.. Groups()], commit: "groups")).Status);
        Saved(
            await SendAsync(
                new CreateSecret(
                    Data.TenantId,
                    Password,
                    Group,
                    "",
                    ["password"],
                    new SecretValues(new Dictionary<string, string> { ["password"] = SecretLeakProbe.Marker }),
                    Scope)));
    }

    private protected async Task<PreparePostgres> PreparationAsync(string name = Requested)
    {
        var group = await DbContext.ResourceGroups.Find(item => item.Name == Group).SingleAsync();
        var scope = await Fixture.Database
            .GetCollection<IsolationScope>("IsolationScopes")
            .Find(item => item.Name == Scope)
            .SingleAsync();
        return Preparation(
            name,
            new AcceptedPostgresReferences(
                Id(),
                group.Id,
                scope.Id,
                TestData.DefaultDeploymentTargetId,
                TestData.DefaultComputeProfileId,
                NamedCatalogTestData.PostgresStorageProfileId,
                (await Secrets.Find(item => item.Name == Password).SingleAsync()).Id));
    }

    private protected PreparePostgres Preparation(string name, AcceptedPostgresReferences accepted) => new(
        Data.TenantId,
        name,
        Group,
        16,
        new PostgresDesiredCapacity(1, 4, PostgresReplicationMode.Asynchronous),
        new PostgresBootstrapReference(Password, "password"),
        accepted);

    /// <summary>A user's request for the cluster of <see cref="Declaration" />, with the password in it.</summary>
    private protected CreatePostgres Creation(
        string name = Requested,
        string group = Group,
        string scope = Scope,
        string password = SecretLeakProbe.Marker) => new(
        Data.TenantId,
        name,
        group,
        16,
        FSharpOption<int>.Some(1),
        FSharpOption<int>.Some(4),
        "postgres-storage",
        null,
        FSharpOption<string>.Some(scope),
        FSharpOption<string>.Some(NamedCatalogTestData.ProfileName),
        new PostgresPassword(password));

    private protected BindSecret Binding(string name = Requested) => new(
        Data.TenantId,
        Password,
        name,
        new ResourceReference("PostgresCluster", name),
        ImmutableDictionary<string, string>.Empty,
        SecretBindingUsage.Bootstrap);

    /// <summary>A change of a user. What is left out stays as it is.</summary>
    private protected ConfigurePostgres Change(
        int? instances = null,
        int? storage = null,
        PostgresReplicationMode? mode = null,
        string? compute = null,
        ResourceVersion? expected = null,
        AcceptedPostgresConfiguration? accepted = null,
        string name = Requested) => new(
        Data.TenantId,
        name,
        Option(instances),
        Option(storage),
        Option(mode),
        Option(compute),
        Option(expected is null ? null : ImmutableHashSet.Create(expected)),
        Option(accepted));

    private protected DeletePostgres Deletion(
        string? confirmation = null,
        AcceptedPostgresRemoval? accepted = null,
        ResourceVersion? expected = null,
        string name = Requested) => new(
        Data.TenantId,
        name,
        Option(expected is null ? null : ImmutableHashSet.Create(expected)),
        Option(confirmation),
        Option(accepted));

    /// <summary>The three phases of a declaration, sent by a user.</summary>
    private protected async Task<PostgresCluster> CreateAsync(string name = Requested)
    {
        Saved(await SendAsync(await PreparationAsync(name)));
        Saved(await SendAsync(Binding(name)));
        Saved(await SendAsync(Change(name: name)));
        return await ClusterAsync(name);
    }

    private protected static ManifestFile[] Groups() =>
    [
        new(
            "groups.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: ResourceGroup
              metadata: { name: {{Group}} }
              spec: { description: PostgreSQL group }
              ---
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: IsolationScope
              metadata: { name: {{Scope}} }
              spec: { resourceGroup: {{Group}} }
              """),
    ];

    private protected static ManifestFile[] Declaration(
        int instances = 1,
        int size = 4,
        string compute = "small") =>
    [
        .. Groups(),
        new(
            "cluster.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: PostgresCluster
              metadata: { name: {{Declared}} }
              spec:
                resourceGroup: {{Group}}
                placement: { computeProfile: {{compute}}, isolationScope: {{Scope}} }
                storage: { sizeGb: {{size}}, profile: postgres-storage }
                version: 16
                instances: {{instances}}
                bootstrapPassword: { secret: {{Password}}, key: password }
              """),
        new(
            "binding.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: SecretBinding
              metadata: { name: {{Declared}} }
              spec:
                secret: {{Password}}
                consumer: { kind: PostgresCluster, name: {{Declared}} }
                usage: Bootstrap
              """),
    ];

    private protected static PostgresSaved Saved(MediatorResult<PostgresCommandOutcome> result)
    {
        if (result.Value is PipelineRejected rejected)
            Assert.Fail($"The pipeline refused the command: {rejected.Reason}");
        if (result.Value is PostgresCommandOutcome.PostgresCommandRefused refused)
            Assert.Fail($"The command was refused: {refused.Item}");
        return Assert.IsType<PostgresCommandOutcome.PostgresCommandSaved>(result.Value).Item;
    }

    private protected static void Saved(MediatorResult<SecretCommandOutcome> result) =>
        Assert.IsType<SecretSaved>(Assert.IsType<SecretCommandOutcome>(result.Value).Value);

    private protected static PostgresCommandError Refused(MediatorResult<PostgresCommandOutcome> result) =>
        Assert.IsType<PostgresCommandOutcome.PostgresCommandRefused>(result.Value).Item;

    private static FSharpOption<T>? Option<T>(T? value)
        where T : struct => value is { } given ? FSharpOption<T>.Some(given) : null;

    private static FSharpOption<T>? Option<T>(T? value)
        where T : class => value is null ? null : FSharpOption<T>.Some(value);

    /// <summary>Work without a user and without a role. Only the IDs that its command carries say what it may use.</summary>
    private protected sealed record Automation : AutomationActor
    {
        public override bool Covers(ResourceCommandTarget target) => true;
    }
}
