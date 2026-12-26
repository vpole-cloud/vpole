// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Backups.Application;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     Backup policies, archives and operations under the resource-group read scope. Each stores its group: a policy
///     its source's group, an archive its placement's group and an operation its archive's group. Lists show only
///     visible groups, every by-ID read and action on a hidden one is the same 404 as a missing one, a visible one
///     needs the action's permission in its group, and a retired archive or an operation of a stopped policy stays
///     authorized by its stored group.
/// </summary>
[Collection(IntegrationTestCollection.Tenant3)]
public sealed class BackupHistoryReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string Route = "/api/v1/backups";
    private const string NotFound = "backups.not-found";
    private const string PermissionRequired = "tenant.authorization.permission-required";
    private const long StaleRevision = 999;

    private readonly TestResourceGroupAccess groupAccess = new();
    private readonly Dictionary<string, Seeded> seeded = new(StringComparer.Ordinal);
    private ResourceGroup visibleA = null!;
    private ResourceGroup hidden = null!;
    private ResourceGroup visibleC = null!;

    protected override void ConfigureTestServices(IServiceCollection services) => groupAccess.ReplaceIn(services);

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        visibleA = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("visible-a"));
        hidden = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("hidden-b"));
        visibleC = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("visible-c"));
        var created = DateTime.UtcNow.AddMinutes(-30);
        foreach (var group in new[] { visibleA, hidden, visibleC })
            for (var index = 0; index < 2; index++)
            {
                created = created.AddSeconds(1);
                var (policy, archive, operation) = await Fixture.Database.InsertBackupHistoryAsync(
                    Data.TenantId,
                    group.Id,
                    $"policy-{index}-{group.Name}",
                    created);
                seeded[group.Id + index] = new Seeded(group.Id, policy.Id, archive.Id, operation.Id);
            }

        // The same shapes in another tenant and visible group, which no scope reaches.
        await Fixture.Database.InsertBackupHistoryAsync(
            ObjectId.GenerateNewId().ToString(),
            visibleA.Id,
            "foreign",
            created.AddSeconds(1));
    }

    [Fact]
    public async Task Lists_show_only_the_visible_groups()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id, visibleC.Id);
        var visible = In(visibleA.Id, visibleC.Id);

        Assert.Equal(visible.Select(item => item.PolicyId).Order(), (await IdsAsync($"{Route}/policies")).Order());
        Assert.Equal(visible.Select(item => item.ArchiveId).Order(), (await IdsAsync($"{Route}/archives")).Order());
        Assert.Equal(visible.Select(item => item.OperationId).Order(), (await OperationIdsAsync(2)).Order());

        groupAccess.Reset(Data.TenantId);
        Assert.Equal(seeded.Count, (await IdsAsync($"{Route}/policies")).Count);
        Assert.Equal(seeded.Count, (await OperationIdsAsync(50)).Count);
    }

    [Fact]
    public async Task Without_a_readable_group_every_list_is_forbidden()
    {
        groupAccess.Select(Data.TenantId);

        foreach (var route in new[] { "policies", "archives", "operations" })
        {
            using var response = await Client.GetAsync($"{Route}/{route}");
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{route}: {body}");
            Assert.Contains(BackupsPermissions.Read, body);
        }
    }

    [Fact]
    public async Task Hidden_history_is_not_found_for_every_read_and_action()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id);

        foreach (var item in In(hidden.Id, visibleC.Id))
        {
            var before = await StoredStateAsync(item);
            foreach (var route in ReadRoutes(item))
                await AssertNotFoundAsync(HttpMethod.Get, route, null);
            foreach (var action in Actions(item))
                await AssertNotFoundAsync(new HttpMethod(action.Method), action.Route, action.Body);
            Assert.Equal(before, await StoredStateAsync(item));
        }
    }

    [Fact]
    public async Task Visible_history_is_readable_and_actions_need_their_permission_in_its_group()
    {
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Viewer });

        foreach (var item in In(visibleA.Id))
        {
            foreach (var route in ReadRoutes(item)
                         .Where(route => !route.EndsWith("/backups", StringComparison.Ordinal)))
            {
                using var response = await Client.GetAsync(route);
                Assert.True(
                    response.StatusCode == HttpStatusCode.OK,
                    $"{route}: {await response.Content.ReadAsStringAsync()}");
            }

            var before = await StoredStateAsync(item);
            foreach (var action in Actions(item))
                await AssertForbiddenAsync(action);
            Assert.Equal(before, await StoredStateAsync(item));
        }

        // A Member may change policies but neither restore nor forget, which need Admin in the group.
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Member });
        foreach (var action in Actions(In(visibleA.Id)[0]).Where(action => action.MinimumRole > TenantRole.Member))
            await AssertForbiddenAsync(action);
        using var stale = await SendAsync(
            HttpMethod.Delete,
            $"{Route}/policies/{In(visibleA.Id)[0].PolicyId}?expectedRevision={StaleRevision}",
            null);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    /// <summary>Retirement does not move history: the archive and its operations stay in their stored group.</summary>
    [Fact]
    public async Task Retired_archives_and_their_operations_keep_their_group_after_the_policy_is_gone()
    {
        var item = In(visibleA.Id)[0];
        await Fixture.Database.BackupPolicies().DeleteOneAsync(policy => policy.Id == item.PolicyId);
        await Fixture.Database
            .BackupArchives()
            .UpdateOneAsync(
                archive => archive.Id == item.ArchiveId,
                Builders<BackupArchive>.Update.Set(archive => archive.Active, false));

        groupAccess.Select(Data.TenantId, visibleA.Id);
        Assert.Contains(item.ArchiveId, await IdsAsync($"{Route}/archives"));
        using (var operation = await Client.GetAsync($"{Route}/operations/{item.OperationId}"))
            Assert.Equal(HttpStatusCode.OK, operation.StatusCode);

        groupAccess.Select(Data.TenantId, visibleC.Id);
        Assert.DoesNotContain(item.ArchiveId, await IdsAsync($"{Route}/archives"));
        await AssertNotFoundAsync(HttpMethod.Get, $"{Route}/operations/{item.OperationId}", null);
        await AssertNotFoundAsync(HttpMethod.Get, $"{Route}/archives/{item.ArchiveId}/backups", null);
    }

    [Fact]
    public async Task Operation_pages_agree_for_mixed_visible_and_hidden_groups()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id, visibleC.Id);
        var expected = In(visibleA.Id, visibleC.Id).Select(item => item.OperationId).ToArray();

        var seen = await OperationIdsAsync(1);

        Assert.Equal(expected.Order(), seen.Order());
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    [Fact]
    public async Task Creating_a_policy_is_authorized_in_its_source_group_and_needs_its_destination()
    {
        var redis = await Fixture.Database.InsertRedisAsync(
            Data.TenantId,
            hidden.Id,
            "source",
            ObjectId.GenerateNewId().ToString());
        var visibleRedis = await Fixture.Database.InsertRedisAsync(
            Data.TenantId,
            visibleA.Id,
            "visible-source",
            ObjectId.GenerateNewId().ToString());
        var hiddenDestination
            = await Fixture.DbContext.InsertBackupDestinationAsync(Data.TenantId, hidden.Id, "hidden");
        var visibleDestination
            = await Fixture.DbContext.InsertBackupDestinationAsync(Data.TenantId, visibleA.Id, "visible");
        var before = await Fixture.Database.BackupPolicies().CountDocumentsAsync(FilterDefinition<BackupPolicy>.Empty);
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Member });

        // A hidden source is the source type's own 404, like a missing one.
        var hiddenSource = await AssertNotFoundAsync(
            HttpMethod.Post,
            $"{Route}/policies",
            PolicyBody("pole/redis", redis.Id, visibleDestination.Id));
        Assert.Contains("redis-services.not-found", hiddenSource);
        Assert.DoesNotContain(hidden.Id, hiddenSource);

        var hiddenTarget = await AssertNotFoundAsync(
            HttpMethod.Post,
            $"{Route}/policies",
            PolicyBody("pole/redis", visibleRedis.Id, hiddenDestination.Id));
        Assert.Contains(NotFound, hiddenTarget);
        Assert.DoesNotContain(hidden.Id, hiddenTarget);

        using (var unknown = await SendAsync(
                   HttpMethod.Post,
                   $"{Route}/policies",
                   PolicyBody("pole/unknown", visibleRedis.Id, visibleDestination.Id)))
        {
            var body = await unknown.Content.ReadAsStringAsync();
            Assert.True(unknown.StatusCode == HttpStatusCode.BadRequest, body);
            Assert.Contains("Body.ResourceType", body);
        }

        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Viewer });
        await AssertForbiddenAsync(
            new GuardedAction(
                "create policy",
                "POST",
                $"{Route}/policies",
                BackupsPermissions.Write,
                TenantRole.Member,
                PolicyBody("pole/redis", visibleRedis.Id, visibleDestination.Id)));

        Assert.Equal(
            before,
            await Fixture.Database.BackupPolicies().CountDocumentsAsync(FilterDefinition<BackupPolicy>.Empty));
    }

    private IReadOnlyList<Seeded> In(params string[] groups) => seeded.Values
        .Where(item => groups.Contains(item.GroupId))
        .OrderBy(item => item.PolicyId)
        .ToArray();

    private static IEnumerable<string> ReadRoutes(Seeded item) =>
    [
        $"{Route}/policies/{item.PolicyId}",
        $"{Route}/operations/{item.OperationId}",
        $"{Route}/archives/{item.ArchiveId}/backups",
    ];

    private static IEnumerable<GuardedAction> Actions(Seeded item) =>
    [
        new(
            "update policy",
            "PUT",
            $"{Route}/policies/{item.PolicyId}",
            BackupsPermissions.Write,
            TenantRole.Member,
            new
            {
                name = "unchanged",
                resourceType = "pole/postgresql",
                resourceId = ObjectId.GenerateNewId().ToString(),
                destinationId = ObjectId.GenerateNewId().ToString(),
                schedule = "0 3 * * *",
                suspended = false,
                retentionDays = 7,
                expectedRevision = StaleRevision,
            }),
        new(
            "stop policy",
            "DELETE",
            $"{Route}/policies/{item.PolicyId}?expectedRevision={StaleRevision}",
            BackupsPermissions.Delete,
            TenantRole.Member),
        new(
            "run backup",
            "POST",
            $"{Route}/policies/{item.PolicyId}/runs",
            BackupsPermissions.Write,
            TenantRole.Member,
            new { idempotencyKey = "scope-" + ObjectId.GenerateNewId() }),
        new(
            "restore",
            "POST",
            $"{Route}/archives/{item.ArchiveId}/restores",
            BackupsPermissions.Restore,
            TenantRole.Admin,
            new
            {
                idempotencyKey = "scope-" + ObjectId.GenerateNewId(),
                name = "restored",
                backupId = "backup",
                confirmed = true,
            }),
        new(
            "forget archive",
            "DELETE",
            $"{Route}/archives/{item.ArchiveId}?confirmed=true",
            BackupsPermissions.ArchivesForget,
            TenantRole.Admin),
    ];

    private static object PolicyBody(
        string resourceType,
        string resourceId,
        string destinationId) => new
    {
        name = "scoped-" + ObjectId.GenerateNewId().ToString()[^8..],
        resourceType,
        resourceId,
        destinationId,
        schedule = "0 2 * * *",
        suspended = false,
        retentionDays = 7,
    };

    private async Task<string> StoredStateAsync(Seeded item)
    {
        var policy = await Fixture.Database.BackupPolicies().Find(p => p.Id == item.PolicyId).SingleOrDefaultAsync();
        var archive = await Fixture.Database.BackupArchives().Find(a => a.Id == item.ArchiveId).SingleOrDefaultAsync();
        var operations = await Fixture.Database
            .BackupOperations()
            .CountDocumentsAsync(o => o.TenantId == Data.TenantId && o.ArchiveId == item.ArchiveId);
        return $"policy={policy?.Revision}/{policy?.Lifecycle};archive={archive?.ReferenceFence}/{archive?.Active};" +
            $"operations={operations}";
    }

    private async Task<IReadOnlyList<string>> IdsAsync(string route)
    {
        using var response = await Client.GetAsync(route);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.EnumerateArray().Select(item => item.GetProperty("id").GetString()!).ToArray();
    }

    /// <summary>Follows the cursor through every page of the operation history.</summary>
    private async Task<IReadOnlyList<string>> OperationIdsAsync(int pageSize)
    {
        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var route = $"{Route}/operations?pageSize={pageSize}" +
                (cursor is null ? "" : $"&after={Uri.EscapeDataString(cursor)}");
            using var response = await Client.GetAsync(route);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {body}");
            using var document = JsonDocument.Parse(body);
            var items = document.RootElement.GetProperty("items").EnumerateArray().ToArray();
            Assert.True(items.Length <= pageSize);
            ids.AddRange(items.Select(item => item.GetProperty("id").GetString()!));
            cursor = document.RootElement.GetProperty("nextCursor").GetString();
        } while (cursor is not null);

        return ids;
    }

    private async Task<string> AssertNotFoundAsync(
        HttpMethod method,
        string route,
        object? body)
    {
        using var response = await SendAsync(method, route, body);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.NotFound,
            $"{method} {route}: {response.StatusCode} {content}");
        return content;
    }

    private async Task AssertForbiddenAsync(GuardedAction action)
    {
        using var response = await SendAsync(new HttpMethod(action.Method), action.Route, action.Body);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{action}: {response.StatusCode} {body}");
        Assert.Contains(PermissionRequired, body);
        Assert.Contains(action.Permission, body);
    }

    private Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string route,
        object? body)
    {
        var request = new HttpRequestMessage(method, route);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return Client.SendAsync(request);
    }

    private sealed record Seeded(
        string GroupId,
        string PolicyId,
        string ArchiveId,
        string OperationId
    );
}
