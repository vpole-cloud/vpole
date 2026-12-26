// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Audit.Application;
using Pole.Features.Backups.Migrations;
using Pole.Features.Backups.Application;
using Pole.Features.Telemetry.Application;
using Pole.Features.Telemetry.Migrations;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Pole.ASP.Helpers;
using Pole.Database;
using Pole.Encryption;
using Pole.Features.ComputeProfiles.Application;
using Pole.Features.ComputeProfiles.Application.Endpoints;
using Pole.Features.ContainerRegistries.Application;
using Pole.Features.ContainerRegistries.Application.Common;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Application;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Endpoints;
using Pole.Features.DeploymentTargets.Application.Validation;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Domains.Application;
using Pole.Features.Domains.Application.Common;
using Pole.Features.Functions.Application;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Migrations;
using Pole.Features.Functions.Runtime.Consumers;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.GitOps.Application;
using Pole.Features.GitProviders.Application;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.Outbox.Application;
using Pole.Features.Postgres.Application;
using Pole.Features.Postgres.Application.Endpoints;
using Pole.Features.Postgres.Migrations;
using Pole.Features.PrivateAccess.Application;
using Pole.Features.Quotas.Application;
using Pole.Features.Quotas.Application.Common;
using Pole.Features.RedisServices.Application;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.SeaweedFS.Application;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.RedisServices.Migrations;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceConnections.Migrations;
using Pole.Features.ResourceDeployments.Application;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceGroups.Application;
using Pole.Features.ResourceGroups.Application.Common;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Search.Application;
using Pole.Features.Search.Application.Common;
using Pole.Features.Secrets.Application;
using Pole.Features.SourceBuilds.Application;
using Pole.Features.SourceBuilds.Application.Common;
using Pole.Features.SourceBuilds.Application.Jobs;
using Pole.Features.StorageProfiles.Application;
using Pole.Features.StorageProfiles.Application.Common;
using Pole.Features.StorageProfiles.Application.Discovery;
using Pole.Features.Tenants.Application;
using Pole.Features.Tenants.Application.Common;
using Pole.Features.Users.Application;
using Pole.Features.Users.Application.Common;
using Pole.Features.Users.Application.Identity;
using Pole.Features.WebServices.Application;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Migrations;
using Pole.Observability;
using Pole.Platform.Hosting;
using Pole.Testing;

namespace Pole.Tests.Integration.Infrastructure;

public sealed class TestApiApplication : IAsyncDisposable
{
    public const string GitHubWebhookSecret = "synthetic-api-integration-webhook-key";

    /// <summary>Sets the connection's remote address, which the in-memory test server leaves empty.</summary>
    public const string TestRemoteAddressHeader = "X-Test-Remote-Address";

    private static readonly Assembly[] Assemblies =
    [
        typeof(AuditFeatureRegistration).Assembly,
        typeof(GitOpsFeature).Assembly,
        typeof(BackupsFeature).Assembly,
        typeof(TelemetryFeature).Assembly,
        typeof(SecretFeature).Assembly,
        typeof(PrivateAccessFeature).Assembly,
        typeof(PostgresFeatureRegistration).Assembly,
        typeof(WebServiceEndpoints).Assembly,
        typeof(RedisServiceEndpoints).Assembly,
        typeof(SeaweedFSFeatureRegistration).Assembly,
        typeof(ComputeProfileApplicationRegistration).Assembly,
        typeof(FunctionAppFeature).Assembly,
        typeof(FunctionRuntimeFeature).Assembly,
        typeof(QuotaEndpoints).Assembly,
        typeof(ResourceGroupEndpoints).Assembly,
        typeof(ResourceDeploymentFeature).Assembly,
        typeof(ResourceConnectionsFeature).Assembly,
        typeof(DomainZoneEndpoints).Assembly,
        typeof(GitProviderEndpoints).Assembly,
        typeof(ContainerRegistryFeature).Assembly,
        typeof(DeploymentTargetFeature).Assembly,
        typeof(SourceBuildFeature).Assembly,
        typeof(SearchEndpoints).Assembly,
        typeof(StorageProfileEndpoints).Assembly,
        typeof(TenantEndpoints).Assembly,
        typeof(UserEndpoints).Assembly,
    ];

    private readonly WebApplication _app;
    private readonly string _encryptionKeyDirectory;

    private TestApiApplication(
        WebApplication app,
        FakeGitHubAppClient gitHubClient,
        TestDeploymentTargetLookup deploymentTargetLookup,
        string encryptionKeyDirectory,
        IntegrationTestScope testScope)
    {
        _app = app;
        _encryptionKeyDirectory = encryptionKeyDirectory;
        GitHubClient = gitHubClient;
        DeploymentTargetLookup = deploymentTargetLookup;
        Client = app.GetTestClient();
        Client.DefaultRequestHeaders.Add(TenantHeaders.TenantId, testScope.TenantId);
        Client.DefaultRequestHeaders.Add(TestAuthenticationHandler.UserHeader, testScope.UserId);
        Client.DefaultRequestHeaders.Add(TestAuthenticationHandler.EmailHeader, testScope.UserEmail);
    }

    public IServiceProvider Services => _app.Services;
    public HttpClient Client { get; }
    public FakeGitHubAppClient GitHubClient { get; }
    private TestDeploymentTargetLookup DeploymentTargetLookup { get; }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        Directory.Delete(_encryptionKeyDirectory, recursive: true);
    }

    public void RejectNewDeploymentTargetWorkloads() => DeploymentTargetLookup.RejectNewWorkloads = true;

    public void AddEligibleDeploymentTarget(string deploymentTargetId, string publicBaseDomain) =>
        DeploymentTargetLookup.AddEligibleTarget(deploymentTargetId, publicBaseDomain);

    public void RejectDeploymentTargetReferenceRemoval() => DeploymentTargetLookup.RejectReferenceRemoval = true;

    public void SetPrivateAccessTargetState(
        bool enabled,
        bool deletionRequested,
        NetworkPolicyReadiness readiness) =>
        DeploymentTargetLookup.SetPrivateAccessTargetState(enabled, deletionRequested, readiness);

    public static async Task<TestApiApplication> StartAsync(
        TestDatabaseScope fixture,
        IntegrationTestScope testScope,
        bool privateAccessEnabled = false,
        Action<IServiceCollection>? configureTestServices = null,
        TestTimings? timings = null)
    {
        await fixture.PrepareAsync();
        using var keyTiming = timings?.Measure("api.encryption-key");
        var encryptionKeyDirectory = Path.Combine(
            Path.GetTempPath(),
            "pole-api-integration-encryption",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(encryptionKeyDirectory);
        var encryptionKeyPath = Path.Combine(encryptionKeyDirectory, "api-v1.key");
        var encryptionKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            await File.WriteAllTextAsync(encryptionKeyPath, Convert.ToBase64String(encryptionKey));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encryptionKey);
        }

        keyTiming?.Dispose();
        using var registrationTiming = timings?.Measure("api.services.register");
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                EnvironmentName = Environments.Development,
            });
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["EnvelopeEncryption:ActiveProviderId"] = LocalKeyFileKeyEncryptionProvider.StableProviderId,
                ["EnvelopeEncryption:LocalKeyFile:ActiveKeyId"] = "api-integration",
                ["EnvelopeEncryption:LocalKeyFile:ActiveKeyVersion"] = "1",
                ["EnvelopeEncryption:LocalKeyFile:Keys:0:Id"] = "api-integration",
                ["EnvelopeEncryption:LocalKeyFile:Keys:0:Version"] = "1",
                ["EnvelopeEncryption:LocalKeyFile:Keys:0:Path"] = encryptionKeyPath,
                ["DeploymentTargets:Bootstrap:Enabled"] = "false",
                ["GitHubWebhook:Secret"] = GitHubWebhookSecret,
                ["PrivateAccess:Enabled"] = privateAccessEnabled.ToString(),
                ["kubernetes:NamespaceNamePrefix"] = "test",
                ["Invitations:Smtp:Host"] = "localhost",
                ["Invitations:Smtp:From"] = "pole@example.test",
            });

        builder.WebHost.UseTestServer();
        builder.Services.AddPoleHttpJson();
        builder.Services.AddTrustedProxies(builder.Configuration);
        builder.Services.AddSingleton(fixture.Client);
        builder.Services.AddSingleton(fixture.Database);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<MongoRunTransaction>();
        var storageDiscovery = new TestStorageDiscoveryService("standard", "fast", "bulk")
            { TenantId = testScope.TenantId };
        builder.Services.AddSingleton(storageDiscovery);
        builder.Services.AddSingleton<DiscoverKubernetesStorageClasses>(storageDiscovery.GetStorageClassesAsync);
        builder.Services.AddSingleton<DiscoverKubernetesStorageClassNames>(storageDiscovery.GetStorageClassNamesAsync);
        builder.Services.AddSingleton<DiscoverKubernetesPersistentVolumes>(storageDiscovery.GetPersistentVolumesAsync);
        builder.Services.AddSingleton<DiscoverKubernetesPersistentVolumeClaims>(
            storageDiscovery.GetPersistentVolumeClaimsAsync);
        builder.Services.AddOutboxPersistence();
        builder.Services.AddGitOpsFeature();
        builder.Services.AddFunctionAppsFeature();
        // Placement creation checks the registered adapter; the rest of the function runtime is not needed here.
        builder.Services.AddSingleton(FunctionResourceDeploymentAdapterRegistration.Descriptor);
        builder.Services.AddResourceDeploymentsFeature(builder.Configuration);
        builder.Services.AddResourceGroupsFeature(builder.Configuration);
        builder.Services.AddResourceConnectionsFeature();
        builder.Services.AddScoped<EnsureRuntimeCellIngressBaseline>(_ => (request, cancellationToken) =>
            Task.FromResult<EnsureRuntimeCellIngressBaselineOutcome>(new RuntimeCellIngressBaselineReady()));
        builder.Services.AddRedisServicesFeature();
        builder.Services.AddSeaweedFSFeature();
        builder.Services.AddPostgresFeature(builder.Configuration);
        builder.Services.AddBackupsFeature();
        builder.Services.AddTelemetryFeature();
        builder.Services.AddSecretsFeature();
        builder.Services.AddPrivateAccessFeature();
        builder.Services.AddTenantsFeature();
        builder.Services.AddUsersFeature(builder.Configuration);
        builder.Services.RemoveAll<IIdentityProvider>();
        builder.Services.AddSingleton<IIdentityProvider, TestIdentityProvider>();
        builder.Services.AddDomainsFeature();
        builder.Services.AddComputeProfilesFeature();
        builder.Services.AddStorageProfilesFeature();
        builder.Services.AddWebServicesFeature();
        builder.Services.AddAuditFeature(builder.Configuration);
        builder.Services.AddQuotasFeature(builder.Configuration);
        builder.Services.AddFeatureMigrations("pole.postgres", typeof(PostgresNameIndexesMigration).Assembly);
        builder.Services.AddFeatureMigrations("pole.redis", typeof(RedisNameIndexesMigration).Assembly);
        builder.Services.AddMigrations(
        [
            .. PolePlatform.MigrationAssemblies,
            typeof(WebServiceSchemaValidationMigration).Assembly,
            typeof(FunctionAppsInitialMigration).Assembly,
            typeof(ResourceConnectionIndexesMigration).Assembly,
            typeof(BackupsIndexesMigration).Assembly,
            typeof(TelemetrySchemaMigration).Assembly,
        ]);
        builder.Services.AddSearchFeature();
        builder.Services.AddGitProvidersFeature(builder.Configuration);
        builder.Services.AddEnvelopeEncryption(builder.Configuration);
        builder.Services.AddDeploymentTargetsFeature(builder.Configuration);
        builder.Services.RemoveAll<ProbeDeploymentTargetConnection>();
        var deploymentTargetProbe = new TestDeploymentTargetProbe();
        builder.Services.AddSingleton(deploymentTargetProbe);
        builder.Services.AddSingleton<ProbeDeploymentTargetConnection>(deploymentTargetProbe.InvokeAsync);
        builder.Services.RemoveAll<LookupDeploymentTarget>();
        builder.Services.RemoveAll<LookupDefaultDeploymentTarget>();
        builder.Services.RemoveAll<ListEligibleDeploymentTargetsForNewWorkload>();
        builder.Services.RemoveAll<AdmitDefaultDeploymentTargetForNewWorkload>();
        builder.Services.RemoveAll<AdmitDeploymentTargetForWorkload>();
        builder.Services.RemoveAll<AdmitDeploymentTargetForNewWorkload>();
        builder.Services.RemoveAll<AdmitDeploymentTargetPublicIngressForNewWorkload>();
        builder.Services.RemoveAll<ListEligiblePublicIngressDeploymentTargetsForNewWorkload>();
        builder.Services.RemoveAll<AdmitDeploymentTargetPublicIngressForDomainReservation>();
        builder.Services.RemoveAll<ApplyDeploymentTargetReferenceChanges>();
        var deploymentTargetLookup = new TestDeploymentTargetLookup();
        builder.Services.AddSingleton<LookupDeploymentTarget>(deploymentTargetLookup.LookupAsync);
        builder.Services.AddSingleton<LookupDefaultDeploymentTarget>(deploymentTargetLookup.LookupDefaultAsync);
        builder.Services.AddSingleton<ListEligibleDeploymentTargetsForNewWorkload>(
            deploymentTargetLookup.ListEligibleAsync);
        builder.Services.AddSingleton<AdmitDefaultDeploymentTargetForNewWorkload>(
            deploymentTargetLookup.AdmitDefaultForNewWorkloadAsync);
        builder.Services.AddSingleton<AdmitDeploymentTargetForWorkload>(deploymentTargetLookup.AdmitForWorkloadAsync);
        builder.Services.AddSingleton<AdmitDeploymentTargetForNewWorkload>(
            deploymentTargetLookup.AdmitForWorkloadPlacementAsync);
        builder.Services.AddSingleton<AdmitDeploymentTargetPublicIngressForNewWorkload>(
            deploymentTargetLookup.AdmitForNewWorkloadAsync);
        builder.Services.AddSingleton<ListEligiblePublicIngressDeploymentTargetsForNewWorkload>(
            deploymentTargetLookup.ListEligiblePublicIngressForNewWorkloadAsync);
        builder.Services.AddSingleton<AdmitDeploymentTargetPublicIngressForDomainReservation>(
            deploymentTargetLookup.AdmitForDomainReservationAsync);
        builder.Services.AddSingleton<ApplyDeploymentTargetReferenceChanges>(
            deploymentTargetLookup.ApplyChangesOutcomeAsync);
        builder.Services.AddSingleton<FenceDeploymentTargetWorkloadConfigurations>(
            deploymentTargetLookup.FenceManyOutcomeAsync);
        builder.Services.AddSingleton<FenceDeploymentTargetForRetainedWorkload>(
            deploymentTargetLookup.FenceForRetainedWorkloadAsync);
        builder.Services.AddSingleton(new HarborOptions());
        builder.Services.AddContainerRegistriesFeature(builder.Configuration);
        builder.Services.AddSingleton<TestSourceBuildJobDispatcher>();
        builder.Services.AddSingleton<DispatchSourceBuildJob>(provider =>
            provider.GetRequiredService<TestSourceBuildJobDispatcher>().Invoke);
        builder.Services.AddSingleton(new SourceBuildExecutionOptions());
        builder.Services.AddSingleton(new BuildKitOptions());
        builder.Services.AddSourceBuildsFeature(builder.Configuration);
        var gitHubClient = new FakeGitHubAppClient();
        builder.Services.RemoveAll<IGitHubAppClient>();
        builder.Services.AddSingleton<IGitHubAppClient>(gitHubClient);
        builder.Services.AddSingleton(
            new GitHubAppOptions
            {
                Enabled = true,
                ClientId = "test-client-id",
                ClientSecret = "test-client-secret",
                AppSlug = "pole-test",
                PrivateKeyPath = "not-used-by-fake.pem",
                PublicBaseUrl = "https://pole.test",
                FrontendBaseUrl = "http://localhost:5173",
            });
        builder.Services.AddValidatorsFromAssemblies(Assemblies);
        builder.Services.AddPoleMediator(Assemblies);
        builder.Services
            .AddAuthentication(TestAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(
                TestAuthenticationHandler.SchemeName,
                _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(Policy.Admin, policy => policy.RequireClaim(Claims.Roles, Roles.Admin));
        });
        builder.Services.AddCors(options =>
        {
            options.AddPolicy(
                "frontend-dev",
                policy => policy.WithOrigins("http://localhost:5173")
                    .AllowAnyHeader()
                    .AllowAnyMethod()
                    .WithExposedHeaders(TraceHeaders.CorrelationId, TraceHeaders.TraceId));
        });

        configureTestServices?.Invoke(builder.Services);
        registrationTiming?.Dispose();
        WebApplication app;
        using (timings?.Measure("api.services.build"))
        {
            app = builder.Build();
        }

        using var mappingTiming = timings?.Measure("api.endpoints.map");
        // The test server has no socket; a test names the connection's address as a client or proxy would.
        app.Use((context, next) =>
        {
            if (IPAddress.TryParse(context.Request.Headers[TestRemoteAddressHeader], out var address))
                context.Connection.RemoteIpAddress = address;
            return next(context);
        });
        app.UseTrustedProxies();
        app.UseTraceContext();
        app.UseCors("frontend-dev");
        app.UsePoleTenantPipeline();
        app.MapGitHubCallbackEndpoints();
        var api = app.MapGroup("/api/v1").RequireTenantContext().RequireAuthorization();
        api.MapAuditEndpoints()
            .MapGitOpsEndpoints()
            .MapSecretEndpoints()
            .MapPrivateAccessEndpoints()
            .MapResourceGroupEndpoints()
            .MapContainerRegistryEndpoints()
            .MapDeploymentTargetEndpoints()
            .MapDeploymentTargetAvailabilityEndpoints()
            .MapDeploymentTargetEncryptionEndpoints()
            .MapWebServiceEndpoints()
            .MapRedisServiceEndpoints()
            .MapSeaweedFSEndpoints()
            .MapResourceDeploymentEndpoints()
            .MapBackupsEndpoints()
            .MapTelemetryEndpoints()
            .MapResourceConnectionEndpoints()
            .MapFunctionAppEndpoints()
            .MapQuotaEndpoints()
            .MapSearchEndpoints()
            .MapDomainZoneEndpoints()
            .MapStorageProfileEndpoints()
            .MapGitProviderEndpoints()
            .MapSourceBuildEndpoints()
            .MapTenantEndpoints()
            .MapUserEndpoints()
            .MapPostgresClusterEndpoints();

        api.MapGroup("/platform/audit-records")
            .WithoutTenantContext()
            .WithTags("PlatformAudit")
            .RequireAuthorization(Policy.Admin)
            .MapPlatformAuditEndpoints();

        api.MapGroup("/platform/compute-profiles")
            .WithoutTenantContext()
            .WithTags("PlatformComputeProfiles")
            .RequireAuthorization(Policy.Admin)
            .MapGetComputeProfilesEndpoint()
            .MapGetComputeProfileEndpoint()
            .MapCreateComputeProfileEndpoint()
            .MapUpdateComputeProfileEndpoint()
            .MapDeleteComputeProfileEndpoint();

        api.MapGroup("/compute-profiles").WithTags("ComputeProfiles").MapGetAvailableComputeProfilesEndpoint();

        mappingTiming?.Dispose();
        using (timings?.Measure("api.host.start"))
        {
            await app.StartAsync();
        }

        return new TestApiApplication(app, gitHubClient, deploymentTargetLookup, encryptionKeyDirectory, testScope);
    }

    public Task StopAsync(CancellationToken cancellationToken = default) => _app.StopAsync(cancellationToken);
}
