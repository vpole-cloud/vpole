// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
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
using Pole.Features.Quotas.Domain;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A user and a declaration that ask for the same resource get the same state, or are refused for the same reason.
///     Both go through the production authorization behavior: the user by role, Git by its operation. Every feature whose
///     commands REST and GitOps share compares them here.
/// </summary>
public abstract class ResourceCommandParityTestBase(
    MongoReplicaSetFixture fixture
) : IsolatedDeclarativePipelineTestBase(fixture)
{
    // Both names have one length and occur nowhere else in the compared documents.
    protected const string Declared = "from-gitops";
    protected const string Requested = "from-a-user";

    private protected abstract ComparedResource Resource { get; }

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.Remove(services.Single(item => item.ImplementationType == typeof(FakeAuthBehaviour<,>)));
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(TenantAuthorizationBehavior<,>));
    }

    /// <summary>Documents that belong to one resource alone, besides its own, its placement and its registration.</summary>
    private protected virtual Task<IReadOnlyList<OwnedDocument>> OwnedDocumentsAsync(BsonDocument resource) =>
        Task.FromResult<IReadOnlyList<OwnedDocument>>([]);

    /// <summary>
    ///     Sends the command as a signed-in member of the tenant, in the scope of one request. With group roles the user
    ///     has only those and none in the tenant.
    /// </summary>
    private protected Task<MediatorResult<TOutcome>> SendAsync<TOutcome>(
        IMediatorRequest<TOutcome> command,
        ResourceGroupRoles? groups = null)
        where TOutcome : notnull => SendAsync(
        command,
        new UserActor(Data.User.UserId, Data.User.Email, IsPlatformAdministrator: false),
        groups);

    private protected async Task<MediatorResult<TOutcome>> SendAsync<TOutcome>(
        IMediatorRequest<TOutcome> command,
        Actor actor,
        ResourceGroupRoles? groups = null)
        where TOutcome : notnull
    {
        await using var request = Services.CreateAsyncScope();
        request.ServiceProvider.GetRequiredService<ActorContext>().Establish(actor);
        request.ServiceProvider.GetRequiredService<ITenantContextAccessor>().Current = new TenantContext(
            Data.TenantId,
            "Test tenant",
            groups is null ? TenantRole.Member : null,
            groups ?? ResourceGroupRoles.None);
        return await request.ServiceProvider.GetRequiredService<IMediator>().Send(command, CancellationToken.None);
    }

    private protected async Task AssertBlockedAsync(RepositoryPipelineResult result, string blocker)
    {
        Assert.Equal(RepositoryPipelineStatus.Blocked, result.Status);
        var receipts = await Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>()
            .Find(item => item.RunId == result.Context!.RunId && item.Kind == Resource.Kind)
            .ToListAsync();
        Assert.Contains(blocker, receipts.Select(item => item.Blocker));
    }

    private protected async Task<long[]> CountsAsync()
    {
        var (eventNamespace, auditNamespace) = (Resource.EventNamespace, Resource.AuditNamespace);
        var resources = await Resources.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);
        var placements
            = await DbContext.ResourceDeployments.CountDocumentsAsync(FilterDefinition<ResourceDeployment>.Empty);
        var events = await DbContext.OutboxMessages.CountDocumentsAsync(item =>
            item.EventType.StartsWith(eventNamespace) || item.EventType.StartsWith("pole.resource-deployments/"));
        var records = await Fixture.Database
            .TenantAuditRecords()
            .CountDocumentsAsync(item => item.ActionId.StartsWith(auditNamespace));
        return [resources, placements, events, records];
    }

    private protected async Task AssertNothingCreatedAsync()
    {
        var counts = await CountsAsync();
        Assert.All(counts, count => Assert.Equal(0, count));
        Assert.All(await UsageAsync(), item => Assert.Equal(0, item.Value));
    }

    private protected async Task<Dictionary<string, long>> UsageAsync()
    {
        var usage = await Fixture.Database
            .GetCollection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(item => item.TenantId == Data.TenantId)
            .SingleOrDefaultAsync();
        return usage?.Values.ToDictionary(item => item.Key.Value, item => item.Value) ?? [];
    }

    private protected static Dictionary<string, long> Twice(Dictionary<string, long> usage) =>
        usage.ToDictionary(item => item.Key, item => item.Value * 2);

    private protected async Task UseIngressAsync()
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

    private protected async Task<ResourceDeployment> PlacementAsync(string name)
    {
        var id = (await ResourceAsync(name))["_id"].ToString();
        return await DbContext.ResourceDeployments.Find(item => item.ResourceId == id).SingleAsync();
    }

    /// <summary>Records what the reconciler does when the network policies of the resource's connections are gone.</summary>
    private protected async Task CleanUpConnectionsAsync(string destination)
    {
        var id = (await ResourceAsync(destination))["_id"].ToString();
        foreach (var connection in await Connections.Find(item => item.DestinationResourceId == id).ToListAsync())
        foreach (var target in Assert.IsType<DeletingResourceConnection>(connection.Lifecycle).Targets)
            await Services.GetRequiredService<RecordResourceConnectionCleanup>()(
                connection.TenantId,
                connection.Id,
                target.Snapshot.PolicyLocation,
                connection.Generation,
                null);
    }

    /// <summary>Leaves only the given kinds in the repository, and approves the plan that removes the rest.</summary>
    private protected async Task<GitReconciliationRun> RemoveFromRepositoryAsync(
        ManifestFile[] files,
        params string[] keptKinds) => await RemoveFromRepositoryAsync(KeptManifests(files, keptKinds));

    /// <summary>Leaves only the given files in the repository, and approves the plan that removes the rest.</summary>
    private protected async Task<GitReconciliationRun> RemoveFromRepositoryAsync(ManifestFile[] kept)
    {
        var run = await RunRemovalAsync(kept);
        Assert.True(run.State is GitRunWaitingCleanup, string.Join(",", run.Diagnostics.Select(item => item.Code)));
        return run;
    }

    /// <summary>The run after its first pass, with a change that somebody makes after the approval.</summary>
    private protected Task<GitReconciliationRun> RunRemovalAsync(
        ManifestFile[] files,
        string[] keptKinds,
        Func<Task>? afterApproval = null) => RunRemovalAsync(KeptManifests(files, keptKinds), afterApproval);

    private ManifestFile[] KeptManifests(ManifestFile[] files, string[] kinds) =>
    [
        .. kinds.Select(kind => AdoptionManifest(kind, files) with { Path = $"{kind}.yaml" })
    ];

    private protected async Task<GitReconciliationRun> RunRemovalAsync(
        ManifestFile[] kept,
        Func<Task>? afterApproval = null,
        string? sourceId = null)
    {
        var sources = Services.GetRequiredService<GitRepositorySources>();
        var owner = (await sources.LoadAsync(Data.TenantId, sourceId ?? source, default))!;
        var identity = new GitSourceIdentity(owner.TenantId, owner.Id);
        repository.Publish(owner.Repository.ExternalRepositoryId, kept, "removed");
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
        if (afterApproval is not null)
            await afterApproval();
        await Services.GetRequiredService<RepositorySourceJob>().ProcessAsync(identity, default);
        return (await sources.RunAsync(owner.TenantId, owner.Id, scheduled.RunId, default))!;
    }

    /// <param name="different">A part that differs on purpose. The test states both values of it.</param>
    private protected async Task AssertSameStateAsync(string? different = null)
    {
        var declared = await StateAsync(Declared);
        var requested = await StateAsync(Requested);
        if (different is not null)
            Assert.True(declared.Remove(different) && requested.Remove(different));

        Assert.Equal(declared.Keys, requested.Keys);
        foreach (var (part, state) in declared)
            Assert.True(state == requested[part], $"{part}\nGitOps: {state}\nUser:   {requested[part]}");
    }

    /// <summary>The expected places are the whole list, so a new difference between the two entries fails.</summary>
    private protected async Task AssertDifferencesAsync(string[] expected)
    {
        var differences = await DifferencesAsync();
        Assert.True(
            differences.Select(item => item[..item.IndexOf(':')]).SequenceEqual(expected),
            string.Join("\n", differences));
    }

    /// <summary>The places where the stored state of both resources differs, with both values.</summary>
    private async Task<string[]> DifferencesAsync()
    {
        var declared = await StateAsync(Declared);
        var requested = await StateAsync(Requested);
        List<string> differences = [];
        foreach (var part in declared.Keys.Union(requested.Keys))
            Compare(part, Read(declared.GetValueOrDefault(part)), Read(requested.GetValueOrDefault(part)));
        return [.. differences];

        // The events and the audit records are lines of text, and the other parts are documents.
        static JsonNode? Read(string? state) => state is null ? null :
            state.StartsWith('{') ? JsonNode.Parse(state) : new JsonObject(
                state.Split('\n').Select((line, index) => KeyValuePair.Create($"{index}", (JsonNode?)line)));

        void Compare(
            string path,
            JsonNode? left,
            JsonNode? right)
        {
            if (left is JsonObject first && right is JsonObject second)
                foreach (var name in first.Select(item => item.Key).Union(second.Select(item => item.Key)))
                    Compare($"{path}.{name}", first[name], second[name]);
            else if (!JsonNode.DeepEquals(left, right))
                differences.Add($"{path}: {left?.ToJsonString()} / {right?.ToJsonString()}");
        }
    }

    /// <summary>
    ///     Everything stored for a resource, without what must differ: its own IDs and name, times, trace IDs, planning
    ///     fences and the actor.
    /// </summary>
    private protected async Task<SortedDictionary<string, string>> StateAsync(string name)
    {
        var resource = await ResourceAsync(name);
        var id = resource["_id"].ToString()!;
        var owned = await OwnedDocumentsAsync(resource);
        var ownIds = owned.SelectMany(item => new[]
            {
                (Id: item.Document["_id"].ToString()!, Label: $"<{item.Label}>"),
                (Id: item.InnerId ?? "", Label: $"<{item.Label}-inner>"),
            })
            .Where(item => item.Id.Length > 0)
            .ToArray();
        var placement = Resource.IsWorkload ? await PlacementAsync(name) : null;
        var state = new SortedDictionary<string, string>(StringComparer.Ordinal);
        List<(string Collection, BsonDocument Filter)> documents =
            [(Resource.Collection, new BsonDocument("_id", resource["_id"]))];
        if (placement is not null)
        {
            documents.Add(("ResourceDeployments", new BsonDocument("_id", ObjectId.Parse(placement.Id))));
            documents.Add(("ResourceRegistrations", new BsonDocument("ResourceId", id)));
        }

        foreach (var (collection, filter) in documents)
        {
            var document = await Fixture.Database.GetCollection<BsonDocument>(collection).Find(filter).SingleAsync();
            document.Remove("_id");
            state.Add(collection, Normalized(document));
        }

        foreach (var (label, document, _) in owned)
        {
            document.Remove("_id");
            state.Add(label, Normalized(document));
        }

        var messages = await DbContext.OutboxMessages
            .Find(FilterDefinition<OutboxMessage>.Empty)
            .SortBy(item => item.Id)
            .ToListAsync();
        state.Add(
            "Events",
            string.Join(
                "\n",
                messages.Where(item => item.PayloadJson.Contains(id, StringComparison.Ordinal) &&
                        (!Resource.IsWorkload || !item.EventType.StartsWith(
                            "pole.resource-connections/",
                            StringComparison.Ordinal)))
                    .Select(item => $"{item.TenantId} {item.EventType} {NormalizedJson(item.PayloadJson)}")));
        // The records and events of a connection differ: Git removes it by an operation of its own.
        var records = (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, id)).Where(item =>
            item.ActionId.StartsWith(Resource.AuditNamespace, StringComparison.Ordinal));
        state.Add(
            "Audit",
            string.Join("\n", records.Select(item => $"{item.ActionId} {string.Join(", ", item.Changes)}")));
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

        string Own(string json) => ownIds.Aggregate(
            json.Replace(id, "<resource>", StringComparison.Ordinal)
                .Replace(placement?.Id ?? "<placement>", "<placement>", StringComparison.Ordinal)
                .Replace(name, "<name>", StringComparison.Ordinal),
            (text, own) => text.Replace(own.Id, own.Label, StringComparison.Ordinal));
    }

    private IMongoCollection<BsonDocument> Resources =>
        Fixture.Database.GetCollection<BsonDocument>(Resource.Collection);

    private Task<BsonDocument> ResourceAsync(string name) =>
        Resources.Find(new BsonDocument("Name", name)).SingleAsync();

    private static void Strip(BsonDocument document)
    {
        foreach (var element in document.Elements.ToArray())
        {
            if (IsTime(element.Value) || element.Name.EndsWith("Fence", StringComparison.Ordinal))
                document.Remove(element.Name);
            else if (element.Value is BsonDocument child)
                Strip(child);
            else if (element.Value is BsonArray items)
                foreach (var item in items.OfType<BsonDocument>())
                    Strip(item);
        }
    }

    /// <summary>A date, or a time with its offset, which some features store as a document.</summary>
    private static bool IsTime(BsonValue value) => value.BsonType == BsonType.DateTime ||
        (value is BsonDocument time && time.Contains("Ticks") && time.Contains("Offset"));

    /// <summary>A resource that is not a workload has neither a placement nor a registration.</summary>
    private protected sealed record ComparedResource(
        string Kind,
        string Collection,
        string EventNamespace,
        string AuditNamespace,
        bool IsWorkload = true
    );

    /// <summary><paramref name="InnerId" /> is an ID generated inside the document, such as the ID of a binding.</summary>
    private protected sealed record OwnedDocument(
        string Label,
        BsonDocument Document,
        string? InnerId = null
    );
}
