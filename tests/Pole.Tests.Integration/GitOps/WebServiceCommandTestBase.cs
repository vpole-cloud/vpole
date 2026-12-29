// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.RedisServices.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Primitives;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceConnections;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>What the tests of the web service commands create, as a user and as a declaration.</summary>
public abstract class WebServiceCommandTestBase(
    MongoReplicaSetFixture fixture
) : ResourceCommandParityTestBase(fixture)
{
    protected const string Group = "web-group";
    protected const string Scope = "web-scope";
    protected const string Token = "web-token";
    protected const string Cache = "shared-cache";

    private protected readonly SecretLeakProbe Leaks = new();

    /// <summary>What another request does between the first read of the placement and the transaction.</summary>
    private protected Func<Task>? AfterPlacementRead { get; set; }

    /// <summary>Refuses to apply a placement after everything of the command is written in its transaction.</summary>
    private protected bool RefuseAfterWrites { get; set; }

    private protected override ComparedResource Resource { get; } = new(
        "WebService",
        "WebServices",
        "pole.web-services/",
        "pole/web-service.");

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

    /// <summary>The releases and the hostnames. A release also says who made it, which must differ.</summary>
    private protected override async Task<IReadOnlyList<OwnedDocument>> OwnedDocumentsAsync(BsonDocument resource)
    {
        var id = resource["_id"].ToString()!;
        var releases = await Fixture.Database
            .GetCollection<BsonDocument>("WebServiceReleases")
            .Find(new BsonDocument("WebServiceId", id))
            .Sort(new BsonDocument("ResourceRevision", 1))
            .ToListAsync();
        foreach (var release in releases)
        foreach (var author in new[] { "ActorUserId", "ActorEmail", "Provenance", "TraceId", "CorrelationId" })
            release.Remove(author);
        var hostnames = await Fixture.Database
            .GetCollection<BsonDocument>("HostnameBindings")
            .Find(new BsonDocument("ResourceId", id))
            .ToListAsync();
        return
        [
            .. releases.Select(item => new OwnedDocument($"release-{item["ResourceRevision"]}", item)),
            .. hostnames.Select(item => new OwnedDocument("hostname", item)),
        ];
    }

    private protected Task<WebService> ServiceAsync(string name = Requested) =>
        WebServices.Find(item => item.Name == name).SingleAsync();

    private protected Task<List<WebServiceRelease>> ReleasesOfAsync(WebService service) => Fixture.Database
        .GetCollection<WebServiceRelease>("WebServiceReleases")
        .Find(item => item.WebServiceId == service.Id)
        .SortBy(item => item.ResourceRevision)
        .ToListAsync();

    private protected async Task<ResourceVersion> VersionAsync(string name = Requested)
    {
        var service = await ServiceAsync(name);
        return new ResourceVersion(service.Id, service.ConfigurationRevision);
    }

    /// <summary>The group and scope of all services here, a cache to connect to, and a user's Secret with a value.</summary>
    private protected async Task PrepareAsync()
    {
        await Fixture.PrepareNamedCatalogAsync();
        await ApplyFilesAsync(Groups(), "groups");
        await CreateTokenAsync(Token);
    }

    private protected async Task CreateTokenAsync(
        string name,
        string group = Group,
        string? scope = Scope) => Assert.IsType<SecretSaved>(
        Assert.IsType<SecretCommandOutcome>(
                (await SendAsync(
                    new CreateSecret(
                        Data.TenantId,
                        name,
                        group,
                        "",
                        ["token"],
                        new SecretValues(new Dictionary<string, string> { ["token"] = SecretLeakProbe.Marker }),
                        scope))).Value)
            .Value);

    private protected async Task ApplyFilesAsync(ManifestFile[] files, string commit)
    {
        var result = await Apply(files, commit: commit);
        Assert.True(
            result.Status == RepositoryPipelineStatus.ConfigurationApplied,
            $"{result.Status}: {string.Join(", ", result.Operations.Select(item => item.Failure))}");
    }

    private protected async Task<PrepareWebService> PreparationAsync(string name = Requested)
    {
        var group = await DbContext.ResourceGroups.Find(item => item.Name == Group).SingleAsync();
        var scope = await Fixture.Database
            .GetCollection<IsolationScope>("IsolationScopes")
            .Find(item => item.Name == Scope)
            .SingleAsync();
        return new PrepareWebService(
            Data.TenantId,
            name,
            Group,
            Spec("one", "production", Token),
            ["web"],
            2,
            "small",
            new AcceptedWebServiceReferences(
                Id(),
                group.Id,
                scope.Id,
                TestData.DefaultDeploymentTargetId,
                TestData.DefaultComputeProfileId,
                null));
    }

    private protected BindSecret Binding(string name = Requested, string secret = Token) => new(
        Data.TenantId,
        secret,
        name,
        new ResourceReference("WebService", name),
        ImmutableDictionary<string, string>.Empty);

    private protected ConfigureWebService Change(
        string tag = "one",
        string mode = "production",
        string? secret = Token,
        WebServiceExposureMode exposure = WebServiceExposureMode.Private,
        int replicas = 2,
        string? compute = null,
        ResourceVersion? expected = null,
        AcceptedWebServiceConfiguration? accepted = null,
        string name = Requested) => new(
        Data.TenantId,
        name,
        Spec(tag, mode, secret),
        ["web"],
        exposure,
        replicas,
        compute,
        expected is null ? null : [expected],
        accepted);

    private protected DeleteWebService Deletion(
        string? confirmation = null,
        AcceptedWebServiceRemoval? accepted = null,
        ResourceVersion? expected = null,
        string name = Requested) => new(
        Data.TenantId,
        name,
        expected is null ? null : [expected],
        confirmation,
        accepted);

    /// <summary>The three phases of a declaration, sent by a user.</summary>
    private protected async Task<WebService> CreateAsync(
        string name = Requested,
        WebServiceExposureMode exposure = WebServiceExposureMode.Private)
    {
        Saved(await SendAsync(await PreparationAsync(name)));
        Assert.IsType<SecretSaved>(Assert.IsType<SecretCommandOutcome>((await SendAsync(Binding(name))).Value).Value);
        Saved(await SendAsync(Change(name: name, exposure: exposure)));
        return await ServiceAsync(name);
    }

    private protected Task ConnectAsync(
        string connection,
        string service = Requested,
        string cache = Cache) => Services.ConnectAsync(
        Data,
        connection,
        new ResourceReference("WebService", service),
        new ResourceReference("RedisService", cache),
        RedisConnectionEndpoints.Redis.Id);

    private protected async Task<string?> ConfirmationAsync(WebService service)
    {
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        return await Services.GetRequiredService<LoadResourceDeletionConfirmation>()(
            new ResourceDeletionConnectionsRequest(
                service.TenantId,
                WebServiceResourceDeployment.ResourceType,
                service.Id),
            session,
            default);
    }

    private protected async Task AddLargeProfileAsync()
    {
        var profiles = Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles");
        var small = await profiles.Find(item => item.Id == TestData.DefaultComputeProfileId).SingleAsync();
        await profiles.InsertOneAsync(
            small with { Id = Id(), TechnicalName = "large", DisplayName = "Large", IsDefault = false });
    }

    private protected static ManifestFile[] Groups() =>
    [
        new(
            "groups.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: ResourceGroup
              metadata: { name: {{Group}} }
              spec: { description: Web services }
              ---
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: IsolationScope
              metadata: { name: {{Scope}} }
              spec: { resourceGroup: {{Group}} }
              ---
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: RedisService
              metadata: { name: {{Cache}} }
              spec:
                resourceGroup: {{Group}}
                placement: { computeProfile: small, isolationScope: {{Scope}} }
                storage: { sizeGb: 4, profile: redis-storage }
              """),
    ];

    /// <summary>The service of <see cref="Change" />, declared.</summary>
    private protected static ManifestFile[] Declaration(
        string tag = "one",
        string mode = "production",
        string compute = "small",
        string exposure = "Private",
        int replicas = 2,
        string name = Declared) =>
    [
        .. Groups(),
        new(
            "service.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: WebService
              metadata: { name: {{name}} }
              spec:
                resourceGroup: {{Group}}
                placement: { computeProfile: {{compute}}, isolationScope: {{Scope}} }
                image: { server: example.test, name: application, tag: {{tag}} }
                exposure: {{exposure}}
                replicas: {{replicas}}
                ports: [{ name: http, servicePort: 80, targetPort: "8080", protocol: TCP }]
                probes:
                  startup: {{Probe}}
                  liveness: {{Probe}}
                  readiness: {{Probe}}
                environment: { APP_MODE: {{mode}} }
                secretEnvironment: { TOKEN: { secret: {{Token}}, key: token } }
                tags: [web]
              """),
        new(
            "binding.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: SecretBinding
              metadata: { name: {{name}} }
              spec:
                secret: {{Token}}
                consumer: { kind: WebService, name: {{name}} }
              """),
    ];

    private const string Probe
        = "{ path: /health, port: \"8080\", initialDelaySeconds: 1, periodSeconds: 5, timeoutSeconds: 2, failureThreshold: 3, successThreshold: 1 }";

    private protected static WebServiceCommandSpec Spec(
        string tag,
        string mode,
        string? secret)
    {
        var probe = new ProbeConfigDto("/health", "8080", 1, 5, 2, 3, 1);
        return new WebServiceCommandSpec(
            new WebServiceImageReference("example.test", "application", tag),
            new WebServiceConfiguration(
                ImmutableDictionary<string, string>.Empty.Add("APP_MODE", mode),
                [new PortMappingDto(80, "8080", "TCP", "http")],
                secret is null
                    ? ImmutableDictionary<string, WebServiceSecretKey>.Empty
                    : ImmutableDictionary<string, WebServiceSecretKey>.Empty.Add(
                        "TOKEN",
                        new WebServiceSecretKey(secret, "token")),
                null),
            null,
            new ProbeSpecDto(probe, probe, probe),
            InternetAccess: false,
            Metrics: null);
    }

    /// <summary>The same change with connections in its environment.</summary>
    private protected static ConfigureWebService With(
        ConfigureWebService change,
        params (string Variable, WebServiceConnectionValue Value)[] connections) => change with
    {
        Spec = change.Spec with
        {
            Config = change.Spec.Config with
            {
                ConnectionEnvironmentReferences = connections.ToImmutableDictionary(
                    item => item.Variable,
                    item => item.Value),
            },
        },
    };

    private protected static void Saved(MediatorResult<WebServiceCommandOutcome> result)
    {
        Assert.True(result.Value is WebServiceCommandOutcome, $"The pipeline refused: {result.Value}");
        if (((WebServiceCommandOutcome)result.Value!).Value is WebServiceCommandError error)
            Assert.Fail($"The command was refused: {Reason(error.Value!)}");

        static object Reason(object refused) => refused is IUnion { Value: { } inner } ? Reason(inner) : refused;
    }

    private protected static object Refused(MediatorResult<WebServiceCommandOutcome> result) => Assert
        .IsType<WebServiceCommandError>(Assert.IsType<WebServiceCommandOutcome>(result.Value).Value)
        .Value!;

    /// <summary>An automation that no accepted plan backs.</summary>
    private protected sealed record Automation : AutomationActor
    {
        public override bool Covers(ResourceCommandTarget target) => true;
    }
}
