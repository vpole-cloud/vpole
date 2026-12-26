// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Endpoints.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Domain;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>A blocked plan names its reason and the resources that block it, for a preview and for a run.</summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class BlockedPlanApiTests(
    MongoReplicaSetFixture fixture
) : RepositorySourceApiTestBase(fixture)
{
    private const string Retained = "GitLifecycleDependencyRetained";

    private readonly TestResourceGroupAccess groupAccess = new();

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        base.ConfigureTestServices(services);
        groupAccess.ReplaceIn(services);
    }

    [Fact]
    public async Task A_connection_made_by_hand_is_named_with_the_page_that_manages_it()
    {
        var source = await Create(files: [RedisManifest(), GroupManifest("kept")]);
        await Run(source.Id);
        var redis = await Fixture.Database
            .GetCollection<Redis>("RedisServices")
            .Find(item => item.TenantId == Data.TenantId)
            .SingleAsync();
        var service = await Fixture.DbContext.InsertWebServiceAsync(Data.SeedWebService(redis.ResourceGroupId));
        var connection = await Fixture.Database.InsertResourceConnectionAsync(
            Data.TenantId,
            "api-cache",
            service.Id,
            redis.ResourceGroupId,
            redis.Id,
            redis.ResourceGroupId);
        source = await Prune(source);
        repository.Publish("repo", [GroupManifest("cache-group"), GroupManifest("kept")]);

        var (problem, diagnostic) = await Block(source);

        Assert.Equal(Retained, problem.GetProperty("reason").GetString());
        foreach (var answer in new[] { problem, diagnostic })
        {
            AssertResource(answer.GetProperty("resource"), "RedisService", "cache", redis.Id);
            var blocker = Assert.Single(answer.GetProperty("blockers").EnumerateArray());
            AssertResource(blocker.GetProperty("resource"), "ResourceConnection", "api-cache", connection.Id);
            AssertResource(blocker.GetProperty("required"), "RedisService", "cache", redis.Id);
            Assert.Equal("Manual", blocker.GetProperty("managedBy").GetString());
            Assert.Equal("Active", blocker.GetProperty("presence").GetString());
            var page = blocker.GetProperty("page");
            Assert.Equal("pole/web-service", page.GetProperty("resourceTypeId").GetString());
            Assert.Equal(service.Id, page.GetProperty("resourceId").GetString());
            AssertCounts(answer, 0, 0);
        }
    }

    [Fact]
    public async Task The_other_user_of_a_credential_is_named_only_for_a_caller_who_reads_every_group()
    {
        var source = await Create(files: [RedisManifest(), GroupManifest("kept")]);
        await Run(source.Id);
        var redis = await Fixture.Database
            .GetCollection<Redis>("RedisServices")
            .Find(item => item.TenantId == Data.TenantId)
            .SingleAsync();
        var credential = await SharedCredentialTestData.InsertAsync(
            Fixture.Database,
            await Group("cache-group"),
            "pole/redis",
            redis.Id);
        source = await Prune(source);
        repository.Publish("repo", [GroupManifest("cache-group"), GroupManifest("kept")]);

        var (problem, diagnostic) = await Block(source);

        foreach (var answer in new[] { problem, diagnostic })
        {
            var blocker = Assert.Single(answer.GetProperty("blockers").EnumerateArray());
            AssertResource(
                blocker.GetProperty("resource"),
                "SecretBinding",
                credential.Name,
                credential.Bindings[1].Id);
            AssertResource(blocker.GetProperty("required"), "RedisService", "cache", redis.Id);
            var page = blocker.GetProperty("page");
            Assert.Equal("pole/secret", page.GetProperty("resourceTypeId").GetString());
            Assert.Equal(credential.Id, page.GetProperty("resourceId").GetString());
        }

        groupAccess.Select(Data.TenantId, (await Group("kept")).Id);
        var hidden = await LatestDiagnostic(source.Id);
        AssertCounts(hidden, 0, 1);
        Assert.DoesNotContain(credential.Name, hidden.GetRawText());
        Assert.DoesNotContain(credential.Id, hidden.GetRawText());
    }

    [Fact]
    public async Task Another_source_a_kept_declaration_and_a_running_deletion_are_told_apart()
    {
        var source = await Create(files: [GroupManifest("old"), ScopeManifest("declared"), GroupManifest("kept")]);
        await Run(source.Id);
        var group = await Group("old");
        var foreign = await AddScope(group, "foreign");
        await AddScope(group, "going", deleting: true);
        var inventory = Fixture.Database.GetCollection<ManagedDeclaration>("ManagedDeclarations");
        var otherSource = ObjectId.GenerateNewId().ToString();
        await inventory.InsertOneAsync(
            await inventory.Find(item => item.SourceId == source.Id && item.Name == "declared").SingleAsync() with
            {
                Id = $"{Data.TenantId}/IsolationScope/foreign",
                Name = "foreign",
                ResourceId = foreign.Id,
                SourceId = otherSource,
            });
        source = await Prune(source);
        repository.Publish("repo", [ScopeManifest("declared"), GroupManifest("kept")]);

        var (problem, diagnostic) = await Block(source);

        foreach (var answer in new[] { problem, diagnostic })
        {
            var blockers = answer.GetProperty("blockers")
                .EnumerateArray()
                .ToDictionary(item => item.GetProperty("resource").GetProperty("name").GetString()!);
            Assert.Equal(["declared", "foreign", "going"], blockers.Keys);
            Assert.Equal("ThisSourceDeclared", blockers["declared"].GetProperty("managedBy").GetString());
            Assert.Equal("AnotherSource", blockers["foreign"].GetProperty("managedBy").GetString());
            Assert.Equal(otherSource, blockers["foreign"].GetProperty("sourceId").GetString());
            Assert.Equal("Manual", blockers["going"].GetProperty("managedBy").GetString());
            Assert.Equal("Deleting", blockers["going"].GetProperty("presence").GetString());
        }
    }

    [Fact]
    public async Task A_long_list_is_cut_and_the_rest_is_counted()
    {
        var source = await BlockedByScopes(23);

        var (problem, diagnostic) = await Block(source);

        foreach (var answer in new[] { problem, diagnostic })
        {
            Assert.Equal(
                Enumerable.Range(0, 20).Select(index => $"scope-{index:00}"),
                answer.GetProperty("blockers")
                    .EnumerateArray()
                    .Select(item => item.GetProperty("resource").GetProperty("name").GetString()));
            AssertCounts(answer, 3, 0);
        }
    }

    [Fact]
    public async Task A_caller_who_cannot_read_every_group_gets_only_the_number()
    {
        var source = await BlockedByScopes(2);
        groupAccess.Select(Data.TenantId, (await Group("kept")).Id);

        var (problem, diagnostic) = await Block(source);

        Assert.Equal(Retained, problem.GetProperty("reason").GetString());
        foreach (var answer in new[] { problem, diagnostic })
        {
            Assert.False(
                answer.TryGetProperty("resource", out var resource) && resource.ValueKind != JsonValueKind.Null);
            Assert.Empty(answer.GetProperty("blockers").EnumerateArray());
            AssertCounts(answer, 0, 2);
            Assert.DoesNotContain("scope-", answer.GetRawText());
            Assert.DoesNotContain("IsolationScope", answer.GetRawText());
            Assert.DoesNotContain("\"old\"", answer.GetRawText());
        }

        // The run keeps the reason for a caller who may see it.
        groupAccess.Reset(Data.TenantId);
        Assert.Equal(2, (await LatestDiagnostic(source.Id)).GetProperty("blockers").GetArrayLength());
    }

    [Fact]
    public async Task An_unavailable_reference_is_named()
    {
        var source = await Create(files: [GroupManifest("old")]);
        await Run(source.Id);
        repository.Publish("repo", [ScopeManifest("added", "absent"), GroupManifest("old")]);

        using var preview = await Client.PostAsJsonAsync(
            $"{Root}/{source.Id}/previews",
            new { intent = "ResourceChanges", expectedRevision = source.Revision, removal = "Remove" });

        var problem = await AssertProblem(preview, HttpStatusCode.Conflict, "gitops.preview-blocked");
        Assert.Equal("DeclarationReferenceUnavailable", problem.GetProperty("reason").GetString());
        Assert.Equal("added", problem.GetProperty("resource").GetProperty("name").GetString());
        var missing = problem.GetProperty("missingReference");
        Assert.Equal("ResourceGroup", missing.GetProperty("kind").GetString());
        Assert.Equal("absent", missing.GetProperty("name").GetString());
    }

    private async Task<RepositorySourceView> BlockedByScopes(int count)
    {
        var source = await Create(files: [GroupManifest("old"), GroupManifest("kept")]);
        await Run(source.Id);
        var group = await Group("old");
        for (var index = 0; index < count; index++)
            await AddScope(group, $"scope-{index:00}");
        source = await Prune(source);
        repository.Publish("repo", [GroupManifest("kept")]);
        return source;
    }

    /// <summary>Asks for a preview and lets the automatic removal of the same commit run.</summary>
    private async Task<(JsonElement Problem, JsonElement Diagnostic)> Block(RepositorySourceView source)
    {
        using var preview = await Client.PostAsJsonAsync(
            $"{Root}/{source.Id}/previews",
            new { intent = "ResourceChanges", expectedRevision = source.Revision, removal = "Remove" });
        var problem = await AssertProblem(preview, HttpStatusCode.Conflict, "gitops.preview-blocked");
        using var sync = await Client.PostAsJsonAsync(
            $"{Root}/{source.Id}/sync",
            new SyncRepositorySourceBody(source.Revision, Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.Accepted, sync.StatusCode);
        await Run(source.Id);
        var diagnostic = await LatestDiagnostic(source.Id);
        Assert.Equal(Retained, diagnostic.GetProperty("code").GetString());
        return (problem, diagnostic);
    }

    private async Task<JsonElement> LatestDiagnostic(string source)
    {
        var current = await Client.GetFromJsonAsync<JsonElement>($"{Root}/{source}");
        var run = current.GetProperty("latestRun");
        Assert.Equal("Blocked", run.GetProperty("status").GetString());
        return Assert.Single(run.GetProperty("diagnostics").EnumerateArray());
    }

    private async Task<RepositorySourceView> Prune(RepositorySourceView source)
    {
        using var response = await Client.PutAsJsonAsync(
            $"{Root}/{source.Id}",
            new UpdateRepositorySourceBody(source.Revision, 300, GitPrunePolicy.Prune));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RepositorySourceView>())!;
    }

    private Task<ResourceGroup> Group(string name) => Fixture.Database
        .GetCollection<ResourceGroup>("ResourceGroups")
        .Find(item => item.TenantId == Data.TenantId && item.Name == name)
        .SingleAsync();

    private async Task<IsolationScope> AddScope(
        ResourceGroup group,
        string name,
        bool deleting = false)
    {
        var scope = IsolationScopeFactory.CreateAdditional(
            Data.TenantId,
            group.Id,
            name,
            IsolationScopeFactory.DefaultOptions);
        if (deleting)
            scope = scope.RequestDeletion(DateTime.UtcNow);
        await Fixture.DbContext.IsolationScopes.InsertOneAsync(scope);
        return scope;
    }

    private static void AssertResource(
        JsonElement resource,
        string kind,
        string name,
        string id)
    {
        Assert.Equal(kind, resource.GetProperty("kind").GetString());
        Assert.Equal(name, resource.GetProperty("name").GetString());
        Assert.Equal(id, resource.GetProperty("resourceId").GetString());
    }

    private static void AssertCounts(
        JsonElement answer,
        int omitted,
        int hidden)
    {
        Assert.Equal(omitted, answer.GetProperty("omittedBlockerCount").GetInt32());
        Assert.Equal(hidden, answer.GetProperty("hiddenBlockerCount").GetInt32());
    }

    private static ManifestFile ScopeManifest(string name, string group = "old") => new(
        $"scope-{name}.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: IsolationScope
          metadata: {name: {{name}}}
          spec: {resourceGroup: {{group}}}
          """);

    private static ManifestFile RedisManifest() => new(
        "redis.yaml",
        """
        apiVersion: gitops.vpole.cloud/v1alpha1
        kind: ResourceGroup
        metadata: {name: cache-group}
        spec: {}
        ---
        apiVersion: gitops.vpole.cloud/v1alpha1
        kind: RedisService
        metadata: {name: cache}
        spec:
          resourceGroup: cache-group
          placement: {computeProfile: small}
          storage: {sizeGb: 4, profile: redis-storage}
        """);
}
