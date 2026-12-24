// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Outbox.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Endpoints;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Contracts;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.StorageProfiles.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A user and a declaration that ask for the same Redis service get the same state, or are refused for the same
///     reason. Both go through the production authorization behavior: the user by role, Git by its operation.
/// </summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class RedisCommandParityTests(
    MongoReplicaSetFixture fixture
) : IsolatedDeclarativePipelineTestBase(fixture)
{
    // Both names have one length and occur nowhere else in the compared documents.
    private const string Declared = "from-gitops";
    private const string Requested = "from-a-user";

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.Remove(services.Single(item => item.ImplementationType == typeof(FakeAuthBehaviour<,>)));
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(TenantAuthorizationBehavior<,>));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Creation_ends_in_the_same_state(bool ingress)
    {
        if (ingress)
            await UseIngressAsync();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(Declaration())).Status);

        var usage = await UsageAsync();

        Saved(await SendAsync(Creation()));

        await AssertSameStateAsync();
        Assert.Equal(Twice(usage), await UsageAsync());
        var placement = await PlacementAsync(Declared);
        Assert.Equal(ingress ? "apps.example.test" : null, placement.ResolvedPlacement.Ingress?.PublicBaseDomain);
        Assert.Equal(2, placement.ResourceRevision);
    }

    [Fact]
    public async Task Changed_tags_and_compute_end_in_the_same_state()
    {
        var profiles = Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles");
        var small = await profiles.Find(item => item.Id == TestData.DefaultComputeProfileId).SingleAsync();
        await profiles.InsertOneAsync(
            small with
            {
                Id = Id(),
                TechnicalName = "large",
                DisplayName = "Large",
                IsDefault = false,
                Resources = ComputeProfileResourceRequirements.Create(
                    ComputeProfileResourceQuantity.Create(900, 1024),
                    ComputeProfileResourceQuantity.Create(1800, 2048)),
            });
        await Apply(Declaration());
        Saved(await SendAsync(Creation()));
        var before = await UsageAsync();

        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply(Declaration("large", "changed"), commit: "changed")).Status);
        var declared = await UsageAsync();
        Saved(
            await SendAsync(
                Change(new UpdateRedisServiceRequestBody(["changed"], new UpdateRedisServicePlacement("large")), await ETagAsync())));

        await AssertSameStateAsync();
        var requested = await UsageAsync();
        Assert.True(declared[CpuQuota.QuotaKey.Value] > before[CpuQuota.QuotaKey.Value]);
        Assert.Equal(
            declared.ToDictionary(item => item.Key, item => item.Value - before[item.Key]),
            requested.ToDictionary(item => item.Key, item => item.Value - declared[item.Key]));
        var placement = await PlacementAsync(Requested);
        Assert.Equal(900, placement.ResolvedPlacement.Compute.Requests.CpuMillis);
        Assert.Equal(3, placement.ResourceRevision);
    }

    /// <summary>Storage is fixed: a user is refused, and Git plans a replacement that somebody has to approve.</summary>
    [Fact]
    public async Task Changed_storage_leaves_the_service_as_it_is()
    {
        await Apply(Declaration());
        Saved(await SendAsync(Creation()));
        var before = await CountsAsync();

        var larger = Declaration()
            .Select(file => file with { Content = file.Content.Replace("sizeGb: 4", "sizeGb: 5", StringComparison.Ordinal) })
            .ToArray();
        Assert.NotEqual(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply(larger, commit: "larger")).Status);
        Assert.IsType<RedisStorageResizeUnsupported>(
            Refused(
                await SendAsync(
                    Change(
                        new UpdateRedisServiceRequestBody(
                            ["production", "cache"],
                            Storage: new RedisStorageSpec(5, "redis-storage"))))));

        Assert.Equal(before, await CountsAsync());
        await AssertSameStateAsync();
    }

    [Fact]
    public async Task A_taken_name_is_refused()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation(Declared)));
        var before = await CountsAsync();

        Assert.IsType<RedisServiceNameAlreadyExists>(Refused(await SendAsync(Creation(Declared))));
        await AssertBlockedAsync(await Apply(Declaration()), nameof(DeclarationAdoptionRequired));

        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task An_exhausted_quota_is_refused()
    {
        await ApplyGroupsAsync();
        await Fixture.Database.GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    Data.TenantId,
                    QuotaDelta.Create([new QuotaValue(RamQuota.QuotaKey, 1)]),
                    DateTime.UtcNow));

        Assert.IsType<QuotaExecutionError>(Refused(await SendAsync(Creation())));
        await AssertBlockedAsync(await Apply(Declaration()), "QuotaUnavailable");

        await AssertNothingCreatedAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_disabled_profile_is_refused(bool compute)
    {
        await ApplyGroupsAsync();
        if (compute)
            await Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles")
                .UpdateOneAsync(
                    item => item.Id == TestData.DefaultComputeProfileId,
                    Builders<ComputeProfile>.Update.Set(item => item.IsEnabled, false));
        else
            await DbContext.StorageProfiles.UpdateOneAsync(
                item => item.Id == NamedCatalogTestData.RedisStorageProfileId,
                Builders<StorageProfile>.Update.Set(item => item.IsEnabled, false));

        Assert.Equal(
            compute
                ? new RedisReferenceUnavailable(RedisReference.ComputeProfile, NamedCatalogTestData.ProfileName)
                : new RedisReferenceUnavailable(RedisReference.StorageProfile, "redis-storage"),
            Refused(await SendAsync(Creation())));
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(Declaration())).Status);

        await AssertNothingCreatedAsync();
    }

    private static CreateRedis Creation(IntegrationTestData data, string name) => new(
        data.TenantId,
        name,
        "redis-group",
        new RedisStorageSpec(4, "redis-storage"),
        ["production", "cache"],
        new RedisPlacementSpec(NamedCatalogTestData.TargetName, NamedCatalogTestData.ProfileName, "private-cache"));

    /// <summary>What the endpoint sends for a change of the user's service.</summary>
    private ConfigureRedis Change(UpdateRedisServiceRequestBody body, string? ifMatch = null) =>
        new UpdateRedisServiceRequest(Requested, body, Data.TenantId, ifMatch).ToCommand();

    /// <summary>
    ///     Git removes a declared connection by an operation of its own and waits for its cleanup; a user removes it with
    ///     the service. After that cleanup both services must be in the same state.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deletion_ends_in_the_same_state(bool connected)
    {
        ManifestFile[] files = connected ? [.. Declaration(), DeclaredConnection()] : Declaration();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        Saved(await SendAsync(Creation()));
        if (connected)
            await ConnectAsync(Requested, "manual");

        var run = await RemoveFromRepositoryAsync(files);
        if (connected)
        {
            await CleanUpConnectionAsync(Declared);
            await ResumeConnectionLifecycleAsync(run);
        }

        var confirmation = (await DeletionAsync()).Confirmation;
        Assert.Equal(connected, confirmation is not null);
        Saved(await SendAsync(new DeleteRedis(Data.TenantId, Requested, ConfirmedConnections: confirmation)));
        if (connected)
            await CleanUpConnectionAsync(Requested);

        await AssertSameStateAsync();
        Assert.All(await UsageAsync(), item => Assert.Equal(0, item.Value));
        Assert.All(
            await RedisResources.Find(FilterDefinition<Redis>.Empty).ToListAsync(),
            redis => Assert.IsType<DeletingRedisLifecycle>(redis.Lifecycle));
        Assert.Equal(0, await Connections.CountDocumentsAsync(FilterDefinition<ResourceConnection>.Empty));
    }

    [Fact]
    public async Task A_user_deletes_only_the_connections_that_they_confirmed()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        await ConnectAsync(Requested, "first");
        var first = await DeletionAsync();
        await ConnectAsync(Requested, "second");
        var both = await DeletionAsync();
        var before = await CountsAsync();
        var usage = await UsageAsync();

        foreach (var outdated in new[] { null, first.Confirmation, "invented" })
            Assert.IsType<RedisConnectionsNotConfirmed>(
                Refused(
                    await SendAsync(new DeleteRedis(Data.TenantId, Requested, ConfirmedConnections: outdated))));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
        Assert.All(
            await Connections.Find(FilterDefinition<ResourceConnection>.Empty).ToListAsync(),
            item => Assert.IsType<ActiveResourceConnection>(item.Lifecycle));
        Assert.Equal(["first", "second"], both.Visible.Select(item => item.Name));
        Assert.All(both.Visible, item => Assert.Equal((Requested, Requested), (item.Source.Name, item.Destination.Name)));
        Assert.Equal(0, both.HiddenCount);
        Saved(
            await SendAsync(new DeleteRedis(Data.TenantId, Requested, ConfirmedConnections: both.Confirmation)));
    }

    private static ManifestFile DeclaredConnection() => new(
        "connection.yaml",
        $$"""
          apiVersion: pole.io/v1alpha1
          kind: ResourceConnection
          metadata:
            name: declared
          spec:
            source: { kind: RedisService, name: {{Declared}} }
            destination: { kind: RedisService, name: {{Declared}} }
            endpoint: {{RedisConnectionEndpoints.Redis.Id}}
          """);

    /// <summary>A user connects the service to itself: the smallest connection that its deletion must remove.</summary>
    private async Task ConnectAsync(string service, string name)
    {
        var redis = await RedisResources.Find(item => item.Name == service).SingleAsync();
        Assert.IsType<ResourceConnection>(
            (await Services.GetRequiredService<PersistResourceConnectionCreation>()(
                new CreateResourceConnectionCommand(
                    Data.TenantId,
                    name,
                    RedisResourceDeployment.ResourceType,
                    redis.Id,
                    RedisResourceDeployment.ResourceType,
                    redis.Id,
                    RedisConnectionEndpoints.Redis.Id),
                Data.Actor)).Value);
    }

    private async Task<ResourceDeletionConnections> DeletionAsync() => Assert.IsType<ResourceDeletionConnections>(
        Assert.IsType<GetRedisServiceDeletionOutcome>(
                (await SendAsync(new GetRedisServiceDeletionRequest(Requested, Data.TenantId))).Value)
            .Value);

    /// <summary>Records what the reconciler does when the network policy of the service's connection is gone.</summary>
    private async Task CleanUpConnectionAsync(string service)
    {
        var redis = await RedisResources.Find(item => item.Name == service).SingleAsync();
        var connection = await Connections.Find(item => item.DestinationResourceId == redis.Id).SingleAsync();
        foreach (var target in Assert.IsType<DeletingResourceConnection>(connection.Lifecycle).Targets)
            await Services.GetRequiredService<RecordResourceConnectionCleanup>()(
                connection.TenantId,
                connection.Id,
                target.Snapshot.PolicyLocation,
                connection.Generation,
                null);
    }

    /// <summary>Removes the service and its connection from the repository, and approves that plan.</summary>
    private async Task<GitReconciliationRun> RemoveFromRepositoryAsync(ManifestFile[] files)
    {
        var sources = Services.GetRequiredService<GitRepositorySources>();
        var owner = (await sources.LoadAsync(Data.TenantId, source, default))!;
        var identity = new GitSourceIdentity(owner.TenantId, owner.Id);
        repository.Publish(
            owner.Repository.ExternalRepositoryId,
            [AdoptionManifest("ResourceGroup", files), AdoptionManifest("IsolationScope", files)],
            "removed");
        var previews = Services.GetRequiredService<GitLifecyclePreviews>();
        var reviewed = (await previews.CreateAsync(
            new CreateLifecyclePreview(
                identity,
                owner.Revision,
                new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove)),
            default)).Value;
        Assert.True(
            reviewed is GitOperationPreview,
            reviewed is GitPreviewRejected rejected ? rejected.Failure.ToString() : reviewed.ToString());
        var preview = (GitOperationPreview)reviewed;
        var scheduled = Assert.IsType<GitLifecycleScheduled>(
            (await previews.ConfirmAsync(
                new ConfirmLifecyclePreview(identity, preview.Id, preview.Revision, Data.UserId),
                TestAuditActors.User,
                default)).Value);
        await Services.GetRequiredService<RepositorySourceJob>().ProcessAsync(identity, default);
        var run = (await sources.RunAsync(owner.TenantId, owner.Id, scheduled.RunId, default))!;
        Assert.True(run.State is GitRunWaitingCleanup, string.Join(",", run.Diagnostics.Select(item => item.Code)));
        return run;
    }

    private async Task<string> ETagAsync()
    {
        var redis = await RedisResources.Find(item => item.Name == Requested).SingleAsync();
        return $"\"{redis.Id}.{redis.Revision}\"";
    }

    private CreateRedis Creation(string name = Requested) => Creation(Data, name);

    private static ManifestFile[] Declaration(string compute = NamedCatalogTestData.ProfileName, string? tag = null) =>
        RedisSnapshot()
            .Select(file => file with
            {
                Content = file.Content
                    .Replace("name: cache\n", $"name: {Declared}\n", StringComparison.Ordinal)
                    .Replace($"computeProfile: {NamedCatalogTestData.ProfileName}", $"computeProfile: {compute}")
                    .Replace("[production, cache]", tag is null ? "[production, cache]" : $"[{tag}]"),
            })
            .ToArray();

    /// <summary>The group and scope that both services use, without the service.</summary>
    private async Task ApplyGroupsAsync()
    {
        var groups = RedisSnapshot()
            .Select(file => file with { Content = file.Content[(file.Content.IndexOf("---", StringComparison.Ordinal) + 4)..] })
            .ToArray();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(groups, commit: "groups")).Status);
    }

    /// <summary>Sends the command as a signed-in member of the tenant, in the scope of one request.</summary>
    private async Task<MediatorResult<TOutcome>> SendAsync<TOutcome>(IMediatorRequest<TOutcome> command)
        where TOutcome : notnull
    {
        await using var request = Services.CreateAsyncScope();
        request.ServiceProvider.GetRequiredService<ActorContext>()
            .Establish(new UserActor(Data.User.UserId, Data.User.Email, IsPlatformAdministrator: false));
        request.ServiceProvider.GetRequiredService<ITenantContextAccessor>().Current = new TenantContext(
            Data.TenantId,
            "Test tenant",
            TenantRole.Member,
            ResourceGroupRoles.None);
        return await request.ServiceProvider.GetRequiredService<IMediator>().Send(command, CancellationToken.None);
    }

    private static void Saved(MediatorResult<RedisCommandOutcome> result)
    {
        if (Assert.IsType<RedisCommandOutcome>(result.Value).Value is RedisCommandError error)
            Assert.Fail($"The command was refused: {Reason(error.Value!)}");

        static object Reason(object refused) =>
            refused is System.Runtime.CompilerServices.IUnion { Value: { } inner } ? Reason(inner) : refused;
    }

    private static object Refused(MediatorResult<RedisCommandOutcome> result) =>
        Assert.IsType<RedisCommandError>(Assert.IsType<RedisCommandOutcome>(result.Value).Value).Value!;

    private async Task AssertBlockedAsync(RepositoryPipelineResult result, string blocker)
    {
        Assert.Equal(RepositoryPipelineStatus.Blocked, result.Status);
        var receipts = await Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>()
            .Find(item => item.RunId == result.Context!.RunId && item.Kind == "RedisService")
            .ToListAsync();
        Assert.Contains(blocker, receipts.Select(item => item.Blocker));
    }

    private async Task<long[]> CountsAsync()
    {
        var redis = await RedisResources.CountDocumentsAsync(FilterDefinition<Redis>.Empty);
        var placements = await DbContext.ResourceDeployments.CountDocumentsAsync(FilterDefinition<ResourceDeployment>.Empty);
        var events = await DbContext.OutboxMessages.CountDocumentsAsync(item =>
            item.EventType.StartsWith("pole.redis/") || item.EventType.StartsWith("pole.resource-deployments/"));
        var records = await Fixture.Database.TenantAuditRecords()
            .CountDocumentsAsync(item => item.ActionId.StartsWith("pole/redis."));
        return [redis, placements, events, records];
    }

    private async Task AssertNothingCreatedAsync()
    {
        var counts = await CountsAsync();
        Assert.All(counts, count => Assert.Equal(0, count));
        Assert.All(await UsageAsync(), item => Assert.Equal(0, item.Value));
    }

    private async Task<Dictionary<string, long>> UsageAsync()
    {
        var usage = await Fixture.Database.GetCollection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(item => item.TenantId == Data.TenantId)
            .SingleOrDefaultAsync();
        return usage?.Values.ToDictionary(item => item.Key.Value, item => item.Value) ?? [];
    }

    private static Dictionary<string, long> Twice(Dictionary<string, long> usage) =>
        usage.ToDictionary(item => item.Key, item => item.Value * 2);

    private async Task UseIngressAsync()
    {
        var targets = Fixture.Database.GetCollection<DeploymentTarget>("DeploymentTargets");
        var target = await targets.Find(item => item.Id == TestData.DefaultDeploymentTargetId).SingleAsync();
        await targets.ReplaceOneAsync(
            item => item.Id == target.Id,
            target with
            {
                WorkloadConfiguration = target.WorkloadConfiguration with
                {
                    Revision = target.WorkloadConfiguration.Revision + 1,
                    Ingress = DeploymentTargetIngressConfiguration.Create("public", "issuer", "apps.example.test"),
                },
            });
    }

    private async Task<ResourceDeployment> PlacementAsync(string name)
    {
        var redis = await RedisResources.Find(item => item.Name == name).SingleAsync();
        return await DbContext.ResourceDeployments.Find(item => item.ResourceId == redis.Id).SingleAsync();
    }

    private async Task AssertSameStateAsync()
    {
        var declared = await StateAsync(Declared);
        var requested = await StateAsync(Requested);

        Assert.Equal(declared.Keys, requested.Keys);
        foreach (var (part, state) in declared)
            Assert.True(state == requested[part], $"{part}\nGitOps: {state}\nUser:   {requested[part]}");
    }

    /// <summary>
    ///     Everything stored for a service, without what must differ: its own IDs and name, times, trace IDs, planning
    ///     fences and the actor.
    /// </summary>
    private async Task<SortedDictionary<string, string>> StateAsync(string name)
    {
        var redis = await RedisResources.Find(item => item.Name == name).SingleAsync();
        var placement = await PlacementAsync(name);
        var state = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (collection, filter) in new[]
                 {
                     ("RedisServices", new BsonDocument("_id", ObjectId.Parse(redis.Id))),
                     ("ResourceDeployments", new BsonDocument("_id", ObjectId.Parse(placement.Id))),
                     ("ResourceRegistrations", new BsonDocument("ResourceId", redis.Id)),
                 })
        {
            var document = await Fixture.Database.GetCollection<BsonDocument>(collection).Find(filter).SingleAsync();
            document.Remove("_id");
            state.Add(collection, Normalized(document));
        }

        var messages = await DbContext.OutboxMessages.Find(FilterDefinition<OutboxMessage>.Empty)
            .SortBy(item => item.Id)
            .ToListAsync();
        state.Add(
            "Events",
            string.Join(
                "\n",
                messages.Where(item => item.PayloadJson.Contains(redis.Id, StringComparison.Ordinal) &&
                        !item.EventType.StartsWith("pole.resource-connections/", StringComparison.Ordinal))
                    .Select(item => $"{item.TenantId} {item.EventType} {NormalizedJson(item.PayloadJson)}")));
        // The records and events of a connection differ: Git removes it by an operation of its own.
        var records = (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, redis.Id))
            .Where(item => item.ActionId.StartsWith("pole/redis.", StringComparison.Ordinal));
        state.Add(
            "Audit",
            string.Join(
                "\n",
                records.Select(item => $"{item.ActionId} {string.Join(", ", item.Changes)}")));
        return state;

        string Normalized(BsonDocument document)
        {
            Strip(document);
            return Own(document.ToJson());
        }

        string NormalizedJson(string json)
        {
            var node = JsonNode.Parse(json)!;
            var core = node["eventCore"]!.AsObject();
            foreach (var each in new[] { "occurredOn", "traceId", "correlationId" })
                Assert.True(core.Remove(each));
            return Own(node.ToJsonString());
        }

        string Own(string json) => json.Replace(redis.Id, "<redis>", StringComparison.Ordinal)
            .Replace(placement.Id, "<placement>", StringComparison.Ordinal)
            .Replace(name, "<name>", StringComparison.Ordinal);
    }

    private static void Strip(BsonDocument document)
    {
        foreach (var element in document.Elements.ToArray())
        {
            if (element.Value.BsonType == BsonType.DateTime || element.Name.EndsWith("Fence", StringComparison.Ordinal))
                document.Remove(element.Name);
            else if (element.Value is BsonDocument child)
                Strip(child);
            else if (element.Value is BsonArray items)
                foreach (var item in items.OfType<BsonDocument>())
                    Strip(item);
        }
    }
}
