// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using Pole.Features.Shared.Models;
using Pole.Features.WebServices.Domain;
using Pole.Features.WebServices.Migrations;
using Pole.Testing;
using Xunit;

namespace Pole.Features.WebServices.Tests.Integration;

[Collection(nameof(WebServicesMongoCollection))]
public sealed class WebServiceSchemaValidationTests(
    WebServicesMongoFixture fixture
) : IAsyncLifetime
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string CollectionName = "WebServices";
    private const string ReleaseCollectionName = "WebServiceReleases";

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Additive_reference_schema_accepts_legacy_and_logical_fields_and_rejects_native_identity()
    {
        await new WebServiceSchemaValidationMigration().Up(fixture.Database);
        await new WebServiceDependencyReferencesSchemaMigration().Up(fixture.Database);
        await new WebServiceProbeKindsSchemaMigration().Up(fixture.Database);
        await new WebServiceProcessSchemaMigration().Up(fixture.Database);
        var service = CreateWebService(new ActiveWebServiceLifecycle());
        service = service with
        {
            Spec = service.Spec with
            {
                Config = service.Spec.Config with
                {
                    ConnectionEnvironmentReferences
                    = ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty.Add(
                        "HOST",
                        new ConnectionEnvironmentReference(
                            ObjectId.GenerateNewId().ToString(),
                            "Host",
                            ConfigurationKey: null)),
                    SecretEnvironmentReferences = ImmutableDictionary<string, SecretEnvironmentReference>.Empty.Add(
                        "PASSWORD",
                        new SecretEnvironmentReference(ObjectId.GenerateNewId().ToString(), "password")),
                },
            },
        };
        await CreateContract().AssertAcceptsAsync([service]);
        await CreateContract()
            .AssertRejectsAsync(
                service,
                document => document["Spec"]["Config"]["SecretEnvironmentReferences"]["PASSWORD"]["SecretId"]
                    = "native-secret-name");
    }

    [Fact]
    public async Task Migration_creates_collection_that_accepts_current_document_shapes()
    {
        await new WebServiceSchemaValidationMigration().Up(fixture.Database);
        await new WebServiceDependencyReferencesSchemaMigration().Up(fixture.Database);
        await new WebServiceProbeKindsSchemaMigration().Up(fixture.Database);
        await new WebServiceProcessSchemaMigration().Up(fixture.Database);
        var contract = CreateContract();

        await contract.AssertStrictErrorValidationAsync();
        await contract.AssertAcceptsAsync(
        [
            CreateWebService(new ActiveWebServiceLifecycle()),
            CreateWebService(
                new ActiveWebServiceLifecycle(),
                secretName: "registry-secret",
                autoscaling: new AutoscalingSpec(1, 5, new AutoscalingMetric("cpu", 70)),
                withConfiguration: true),
            CreateWebService(new DeletingWebServiceLifecycle(DateTime.UtcNow)),
        ]);
    }

    [Fact]
    public async Task Migration_updates_existing_collection_and_rejects_missing_tenant_scope()
    {
        await fixture.Database.CreateCollectionAsync(CollectionName);
        await new WebServiceSchemaValidationMigration().Up(fixture.Database);
        await new WebServiceDependencyReferencesSchemaMigration().Up(fixture.Database);
        await new WebServiceProbeKindsSchemaMigration().Up(fixture.Database);
        await new WebServiceProcessSchemaMigration().Up(fixture.Database);
        var contract = CreateContract();

        await contract.AssertStrictErrorValidationAsync();
        await contract.AssertRejectsAsync(
            CreateWebService(new ActiveWebServiceLifecycle()),
            document => document.Remove(nameof(WebService.TenantId)));
    }

    [Fact]
    public async Task Validator_rejects_deleting_lifecycle_without_requested_timestamp()
    {
        await new WebServiceSchemaValidationMigration().Up(fixture.Database);
        await new WebServiceDependencyReferencesSchemaMigration().Up(fixture.Database);
        await new WebServiceProbeKindsSchemaMigration().Up(fixture.Database);
        await new WebServiceProcessSchemaMigration().Up(fixture.Database);

        await CreateContract()
            .AssertRejectsAsync(
                CreateWebService(new DeletingWebServiceLifecycle(DateTime.UtcNow)),
                document => document[nameof(WebService.Lifecycle)]
                    .AsBsonDocument
                    .Remove(nameof(DeletingWebServiceLifecycle.RequestedAtUtc)));
    }

    [Fact]
    public async Task Validator_rejects_unknown_lifecycle_discriminator()
    {
        await new WebServiceSchemaValidationMigration().Up(fixture.Database);
        await new WebServiceDependencyReferencesSchemaMigration().Up(fixture.Database);
        await new WebServiceProbeKindsSchemaMigration().Up(fixture.Database);
        await new WebServiceProcessSchemaMigration().Up(fixture.Database);

        await CreateContract()
            .AssertRejectsAsync(
                CreateWebService(new ActiveWebServiceLifecycle()),
                document => document[nameof(WebService.Lifecycle)].AsBsonDocument["_t"] = new BsonArray
                    { "WebServiceLifecycle", "UnknownWebServiceLifecycle" });
    }

    [Fact]
    public async Task Validator_requires_a_known_exposure_mode()
    {
        await new WebServiceSchemaValidationMigration().Up(fixture.Database);
        await new WebServiceDependencyReferencesSchemaMigration().Up(fixture.Database);
        await new WebServiceProbeKindsSchemaMigration().Up(fixture.Database);
        await new WebServiceProcessSchemaMigration().Up(fixture.Database);
        var contract = CreateContract();

        await contract.AssertRejectsAsync(
            CreateWebService(new ActiveWebServiceLifecycle()),
            document => document[nameof(WebService.Exposure)].AsBsonDocument.Remove("Mode"));
        await contract.AssertRejectsAsync(
            CreateWebService(new ActiveWebServiceLifecycle()),
            document => document[nameof(WebService.Exposure)].AsBsonDocument["Mode"] = "Internal");
    }

    [Fact]
    public async Task ReleaseMigration_accepts_every_action_and_outcome_of_a_release()
    {
        await MigrateReleasesAsync();
        var release = CreateRelease();

        await ReleaseContract()
            .AssertAcceptsAsync(
            [
                .. Enum.GetValues<WebServiceReleaseAction>()
                    .Select(action => release with { Id = ObjectId.GenerateNewId().ToString(), Action = action }),
                .. Enum.GetValues<WebServiceReleaseOutcome>()
                    .Select(outcome => release with { Id = ObjectId.GenerateNewId().ToString(), Outcome = outcome }),
                .. Enum.GetValues<WebServiceReleaseDeploymentOutcome>()
                    .Select(outcome => release with
                    {
                        Id = ObjectId.GenerateNewId().ToString(),
                        Deployment = release.Deployment with { Outcome = outcome },
                    }),
            ]);
    }

    [Fact]
    public async Task ReleaseMigration_rejects_a_list_of_deployments_and_removed_values()
    {
        await MigrateReleasesAsync();
        var contract = ReleaseContract();

        await contract.AssertRejectsAsync(
            CreateRelease(),
            document =>
            {
                document["Deployments"] = new BsonArray { document["Deployment"] };
                document.Remove("Deployment");
            });
        await contract.AssertRejectsAsync(CreateRelease(), document => document.Remove("Deployment"));
        await contract.AssertRejectsAsync(CreateRelease(), document => document["Outcome"] = "PartiallyFailed");
        await contract.AssertRejectsAsync(CreateRelease(), document => document["Action"] = "AddDeployment");
        await contract.AssertRejectsAsync(
            CreateRelease(),
            document => document["Deployment"].AsBsonDocument["Outcome"] = "Removed");
    }

    [Fact]
    public async Task ReleaseMigration_accepts_changes_with_and_without_values_and_nothing_else_in_them()
    {
        await MigrateReleasesAsync();
        var contract = ReleaseContract();
        var release = CreateRelease() with
        {
            Changes =
            [
                new WebServiceReleaseChange("environmentVariables", null),
                new WebServiceReleaseChange("image.tag", new WebServiceReleaseChangeValues(null, "1.28")),
            ],
        };

        await contract.AssertAcceptsAsync(
        [
            release,
            release with { Id = ObjectId.GenerateNewId().ToString(), Changes = [] },
            // Every release that was stored before.
            release with { Id = ObjectId.GenerateNewId().ToString(), Changes = null },
        ]);
        await contract.AssertRejectsAsync(
            release with { Id = ObjectId.GenerateNewId().ToString() },
            document => document["Changes"][0]["Value"] = "secret");
    }

    [Fact]
    public async Task Probes_are_stored_with_one_known_kind_or_not_at_all()
    {
        await new WebServiceSchemaValidationMigration().Up(fixture.Database);
        await new WebServiceDependencyReferencesSchemaMigration().Up(fixture.Database);
        await new WebServiceProbeKindsSchemaMigration().Up(fixture.Database);
        await new WebServiceProcessSchemaMigration().Up(fixture.Database);
        var contract = CreateContract();
        var service = With(
            new ProbeSpec(
                Check(new HttpProbe("/health", "8080")),
                Check(new TcpProbe("1883")),
                Check(new CommandProbe(new ProcessArguments(["cat", "/tmp/ready"])))));

        await contract.AssertStrictErrorValidationAsync();
        await contract.AssertAcceptsAsync([service, With(new ProbeSpec(null, null, null))]);
        await contract.AssertRejectsAsync(service, document => Probes(document).Remove("Readiness"));
        await contract.AssertRejectsAsync(service, document => Probes(document)["Startup"]["Action"]["Port"] = "");
        await contract.AssertRejectsAsync(
            service,
            document => Probes(document)["Liveness"]["Action"]["_t"] = new BsonArray { "ProbeAction", "GrpcProbe" });
        await contract.AssertRejectsAsync(
            service,
            document => Probes(document)["Readiness"]["Action"]["Command"]["Values"] = new BsonArray());
        await contract.AssertRejectsAsync(
            service,
            document => Probes(document)["Startup"] = new BsonDocument { ["Path"] = "/health", ["Port"] = "8080" });
        return;

        static BsonDocument Probes(BsonDocument document) => document["Spec"]["Probes"].AsBsonDocument;

        static ProbeConfig Check(ProbeAction action) => new(action, 10, 10, 5, 3, 1);

        static WebService With(ProbeSpec probes)
        {
            var service = CreateWebService(new ActiveWebServiceLifecycle());
            return service with { Spec = service.Spec with { Probes = probes } };
        }
    }

    [Fact]
    public async Task Command_arguments_and_user_are_stored_only_with_values_that_can_run()
    {
        await new WebServiceSchemaValidationMigration().Up(fixture.Database);
        await new WebServiceDependencyReferencesSchemaMigration().Up(fixture.Database);
        await new WebServiceProbeKindsSchemaMigration().Up(fixture.Database);
        await new WebServiceProcessSchemaMigration().Up(fixture.Database);
        var contract = CreateContract();
        var plain = CreateWebService(new ActiveWebServiceLifecycle());
        var service = CreateWebService(new ActiveWebServiceLifecycle());
        service = service with
        {
            Spec = service.Spec with
            {
                Command = new ProcessArguments(["node"]),
                Args = new ProcessArguments(["worker.js", ""]),
                UserId = 1000,
            },
        };

        await contract.AssertStrictErrorValidationAsync();
        await contract.AssertAcceptsAsync([service, plain]);
        await contract.AssertRejectsAsync(service, document => document["Spec"]["UserId"] = 0);
        await contract.AssertRejectsAsync(service, document => document["Spec"]["Command"]["Values"] = new BsonArray());
        await contract.AssertRejectsAsync(
            service,
            document => document["Spec"]["Args"] = new BsonArray { "worker.js" });
    }

    private async Task MigrateReleasesAsync()
    {
        await new WebServiceReleaseSchemaValidationMigration().Up(fixture.Database);
        await new WebServiceSingleDeploymentReleaseSchemaMigration().Up(fixture.Database);
        await new WebServiceReleaseChangesMigration().Up(fixture.Database);
    }

    private MongoDocumentContractTester<WebServiceRelease> ReleaseContract() =>
        new(fixture.Database, ReleaseCollectionName);

    private static WebServiceRelease CreateRelease() => WebServiceReleaseFactory.CreatePending(
        TenantId,
        ObjectId.GenerateNewId().ToString(),
        2,
        WebServiceReleaseAction.Update,
        null,
        null,
        CreateWebService(new ActiveWebServiceLifecycle()).Spec,
        new WebServiceReleaseDeployment(
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ResourceRevision: 2,
            DeploymentGeneration: 1,
            WebServiceReleaseDeploymentOutcome.Pending,
            CompletedAtUtc: null,
            FailureCode: null,
            FailureMessage: null),
        null,
        null,
        new WebServiceReleaseFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow),
        WebServiceExposure.Create(WebServiceExposureMode.Public));

    private MongoDocumentContractTester<WebService> CreateContract() => new(fixture.Database, CollectionName);

    private static WebService CreateWebService(
        WebServiceLifecycle lifecycle,
        string? secretName = null,
        AutoscalingSpec? autoscaling = null,
        bool withConfiguration = false) => WebServiceFactory.Create(
        "api",
        TenantId,
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        new WebServiceSpec(
            new ImageInfo("registry.example.com", "team/api", "latest", secretName),
            new WebServiceConfig
            {
                EnvironmentVariables = withConfiguration
                    ? ImmutableDictionary<string, string>.Empty.Add("ASPNETCORE_ENVIRONMENT", "Development")
                    : ImmutableDictionary<string, string>.Empty,
                PortMappings = withConfiguration
                    ? ImmutableList.Create(new PortMapping(80, "8080", "TCP", "http"))
                    : ImmutableList<PortMapping>.Empty,
                ConnectionEnvironmentReferences = ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty,
                SecretEnvironmentReferences = ImmutableDictionary<string, SecretEnvironmentReference>.Empty,
            },
            autoscaling,
            CreateProbes(),
            InternetAccess: false,
            Metrics: null,
            Command: null,
            Args: null,
            UserId: null),
        WebServiceExposure.Create(generatedHostnameLabelPrefix: "api"),
        WebServiceFactory.DefaultOptions with
        {
            Id = ObjectId.GenerateNewId().ToString(),
            Tags = withConfiguration ? ImmutableHashSet.Create("development") : ImmutableHashSet<string>.Empty,
            Events = withConfiguration
                ? ImmutableList.Create(new ServiceEvent(DateTime.UtcNow, "created"))
                : ImmutableList<ServiceEvent>.Empty,
            Lifecycle = lifecycle,
        });

    private static ProbeSpec CreateProbes()
    {
        var probe = new ProbeConfig(new HttpProbe("/health", "8080"), 10, 10, 5, 3, 1);
        return new ProbeSpec(probe, probe, probe);
    }
}
