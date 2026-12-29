// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Domain;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.RedisServices.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Primitives;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceConnections;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>What the tests of the Functions commands create, as a user and as a declaration.</summary>
public abstract class FunctionCommandTestBase(
    MongoReplicaSetFixture fixture
) : ResourceCommandParityTestBase(fixture)
{
    protected const string Group = "function-group";
    protected const string Scope = "function-scope";
    protected const string Token = "function-token";
    protected const string Cache = "shared-cache";
    private const string TokenEnvironment = $"{{ TOKEN: {{ secret: {Token}, key: token }} }}";

    private protected readonly SecretLeakProbe Leaks = new();

    /// <summary>What another request does between the first read of the placement and the transaction.</summary>
    private protected Func<Task>? AfterPlacementRead { get; set; }

    /// <summary>Refuses to apply a placement after everything of the command is written in its transaction.</summary>
    private protected bool RefuseAfterWrites { get; set; }

    private protected override ComparedResource Resource { get; } = new(
        "FunctionApp",
        "FunctionApps",
        "pole.functions/",
        "pole/function-app.");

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

    /// <summary>The revisions, the public route, the timer, and the generated IDs of the triggers that they repeat.</summary>
    private protected override async Task<IReadOnlyList<OwnedDocument>> OwnedDocumentsAsync(BsonDocument resource)
    {
        var id = resource["_id"].ToString();
        var revisions = await DocumentsAsync("FunctionRevisions");
        var routes = await DocumentsAsync("FunctionRouteBindings");
        var timers = await DocumentsAsync("FunctionTimerStates");
        return
        [
            .. revisions.OrderBy(item => item["RevisionNumber"].AsInt32)
                .Select(item => new OwnedDocument($"revision-{item["RevisionNumber"]}", item)),
            .. routes.Select(item => new OwnedDocument("route", item)),
            .. timers.Select(item => new OwnedDocument("timer", item)),
            .. revisions.SelectMany(item => item["Spec"]["Handlers"].AsBsonArray)
                .Select(handler => (Name: handler["Name"].AsString, Trigger: handler["Trigger"]["TriggerId"]))
                .Distinct()
                .Select(item => new OwnedDocument($"{item.Name}-trigger", new BsonDocument("_id", item.Trigger))),
        ];

        Task<List<BsonDocument>> DocumentsAsync(string collection) => Fixture.Database
            .GetCollection<BsonDocument>(collection)
            .Find(new BsonDocument("FunctionAppId", id))
            .ToListAsync();
    }

    private protected Task<FunctionApp> AppAsync(string name = Requested) =>
        FunctionApps.Find(item => item.NormalizedName == name).SingleAsync();

    private protected async Task<ResourceVersion> VersionAsync(string name = Requested)
    {
        var app = await AppAsync(name);
        return new ResourceVersion(app.Id, app.Revision);
    }

    private protected string RouteOf(string name) => $"{name}-{Data.TenantId}";

    /// <summary>The group and scope of all apps here, a service to connect to, and a user's Secret with a value.</summary>
    private protected async Task PrepareAsync()
    {
        await SeedFunctionPlanningCatalog();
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
            string.Join(", ", result.Operations.Select(item => item.Failure)));
    }

    private protected async Task<PrepareFunctionApp> PreparationAsync(string name = Requested, string? route = null)
    {
        var group = await DbContext.ResourceGroups.Find(item => item.Name == Group).SingleAsync();
        var scope = await Fixture.Database
            .GetCollection<IsolationScope>("IsolationScopes")
            .Find(item => item.Name == Scope)
            .SingleAsync();
        return new PrepareFunctionApp(
            Data.TenantId,
            name,
            route ?? RouteOf(name),
            Group,
            Resources(),
            new AcceptedFunctionReferences(
                Id(),
                group.Id,
                scope.Id,
                TestData.DefaultDeploymentTargetId,
                TestData.DefaultComputeProfileId));
    }

    private protected BindSecret Binding(string name = Requested, string secret = Token) => new(
        Data.TenantId,
        secret,
        name,
        new ResourceReference("FunctionApp", name),
        ImmutableDictionary<string, string>.Empty);

    private protected ConfigureFunctionApp Change(
        string tag = "one",
        string mode = "production",
        string? secret = Token,
        string? compute = null,
        ResourceVersion? expected = null,
        AcceptedFunctionConfiguration? accepted = null,
        string name = Requested) => new(
        Data.TenantId,
        name,
        Spec(tag, mode, secret),
        ["functions"],
        compute,
        expected is null ? null : [expected],
        accepted);

    private protected DeleteFunctionApp Deletion(
        string? confirmation = null,
        AcceptedFunctionRemoval? accepted = null,
        ResourceVersion? expected = null,
        string name = Requested) => new(
        Data.TenantId,
        name,
        expected is null ? null : [expected],
        confirmation,
        accepted);

    /// <summary>A Secret can be bound only to an app that exists, so a creation with one is refused.</summary>
    private protected CreateFunctionApp Creation(
        string name = Requested,
        string? route = null,
        string? compute = "small",
        string? secret = null) => new(
        Data.TenantId,
        name,
        route ?? RouteOf(name),
        Group,
        Spec("one", "production", secret),
        ["functions"],
        new FunctionAppPlacementSpec(Scope, compute));

    /// <summary>The three phases of a declaration, sent by a user.</summary>
    private protected async Task<FunctionApp> CreateAsync(string name = Requested)
    {
        Saved(await SendAsync(await PreparationAsync(name)));
        Assert.IsType<SecretSaved>(Assert.IsType<SecretCommandOutcome>((await SendAsync(Binding(name))).Value).Value);
        Saved(await SendAsync(Change(name: name)));
        return await AppAsync(name);
    }

    /// <summary>What the runtime does when the pods of the waiting revision are ready.</summary>
    private protected async Task PromoteAsync(string name = Requested)
    {
        var app = await AppAsync(name);
        Assert.IsType<FunctionRevisionLifecycleCompleted>(
            (await Services.GetRequiredService<MarkFunctionRevisionReady>()(
                app.TenantId,
                app.Id,
                app.PendingRevisionId!)).Value);
        Assert.IsType<FunctionRevisionLifecycleCompleted>(
            (await Services.GetRequiredService<PromoteFunctionRevision>()(app.TenantId, app.Id, app.PendingRevisionId!))
            .Value);
    }

    private protected Task ConnectAsync(string connection, string app = Requested) => Services.ConnectAsync(
        Data,
        connection,
        new ResourceReference("FunctionApp", app),
        new ResourceReference("RedisService", Cache),
        RedisConnectionEndpoints.Redis.Id);

    private protected async Task<string?> ConfirmationAsync(FunctionApp app)
    {
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        return await Services.GetRequiredService<LoadResourceDeletionConfirmation>()(
            new ResourceDeletionConnectionsRequest(app.TenantId, FunctionResourceDeployment.ResourceType, app.Id),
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
              spec: { description: Functions }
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

    /// <summary>The app of <see cref="Change" />, declared.</summary>
    private protected ManifestFile[] Declaration(
        string tag = "one",
        string mode = "production",
        string compute = "small",
        string? route = null,
        bool secret = true) =>
    [
        .. Groups(),
        new(
            "function.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: FunctionApp
              metadata: { name: {{Declared}} }
              spec:
                resourceGroup: {{Group}}
                functionRoute: {{route ?? RouteOf(Declared)}}
                placement: { computeProfile: {{compute}}, isolationScope: {{Scope}} }
                image: { server: example.test, name: function, tag: {{tag}} }
                environment: { APP_MODE: {{mode}} }
                secretEnvironment: {{(secret ? TokenEnvironment : "{}")}}
                resources:
                  requests: { cpuMillis: 100, memoryMi: 256 }
                  limits: { cpuMillis: 500, memoryMi: 512 }
                scaling:
                  minInstances: 0
                  maxInstances: 2
                  targetConcurrencyPerInstance: 1
                  maxConcurrencyPerInstance: 10
                  scaleDownDelaySeconds: 60
                  activationTimeoutSeconds: 120
                handlers:
                  - name: hello
                    maxConcurrencyPerInstance: 10
                    trigger: { route: hello, methods: [GET], exposure: Internal, type: http }
                  - name: clock
                    maxConcurrencyPerInstance: 1
                    trigger:
                      type: timer
                      cron: '*/5 * * * *'
                      concurrencyPolicy: Forbid
                      misfirePolicy: Skip
                      retry: { maxAttempts: 2, backoffSeconds: [5] }
                tags: [functions]
              """),
        .. secret ? new[] { DeclaredBinding() } : [],
    ];

    private static ManifestFile DeclaredBinding() => new(
        "binding.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: SecretBinding
          metadata: { name: {{Declared}} }
          spec:
            secret: {{Token}}
            consumer: { kind: FunctionApp, name: {{Declared}} }
          """);

    private static FunctionResources Resources() => new(
        new FunctionResourceValues(100, 256),
        new FunctionResourceValues(500, 512));

    private static FunctionAppSpec Spec(
        string tag,
        string mode,
        string? secret) => new(
        new FunctionImageRequest("example.test", "function", tag),
        new FunctionAppConfiguration(
            ImmutableDictionary<string, string>.Empty.Add("APP_MODE", mode),
            secret is null
                ? ImmutableDictionary<string, FunctionSecretKey>.Empty
                : ImmutableDictionary<string, FunctionSecretKey>.Empty.Add(
                    "TOKEN",
                    new FunctionSecretKey(secret, "token"))),
        Resources(),
        new FunctionScalingPolicy(0, 2, 1, 10, 60, 120),
        [
            // A declaration orders its handlers by name. A user keeps the order of the request.
            new FunctionHandlerRequest(
                "clock",
                1,
                new TimerFunctionTriggerRequest(
                    "*/5 * * * *",
                    TimerConcurrencyPolicy.Forbid,
                    TimerMisfirePolicy.Skip,
                    new FunctionRetryPolicy(2, [5]))),
            new FunctionHandlerRequest(
                "hello",
                10,
                new HttpFunctionTriggerRequest("hello", ["GET"], FunctionExposure.Internal)),
        ]);

    private protected static void Saved(MediatorResult<FunctionCommandOutcome> result)
    {
        Assert.True(result.Value is FunctionCommandOutcome, $"The pipeline refused: {result.Value}");
        if (((FunctionCommandOutcome)result.Value!).Value is FunctionCommandError error)
            Assert.Fail($"The command was refused: {Reason(error.Value!)}");

        static object Reason(object refused) => refused is System.Runtime.CompilerServices.IUnion { Value: { } inner }
            ? Reason(inner)
            : refused;
    }

    private protected static object Refused(MediatorResult<FunctionCommandOutcome> result) => Assert
        .IsType<FunctionCommandError>(Assert.IsType<FunctionCommandOutcome>(result.Value).Value)
        .Value!;

    /// <summary>An automation that no accepted plan backs.</summary>
    private protected sealed record Automation : AutomationActor
    {
        public override bool Covers(ResourceCommandTarget target) => true;
    }
}
