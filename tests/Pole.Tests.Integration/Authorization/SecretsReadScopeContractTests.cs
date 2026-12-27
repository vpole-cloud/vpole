// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SeaweedFS.Application;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Domain;
using Pole.Features.WebServices.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     The shared contract for Secrets, whose list pages by cursor without totals and has no group filter, plus the
///     binding targets: binding needs write access to the consumer in its own group, and an unknown consumer type is
///     a validation problem.
/// </summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class SecretsReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ResourceGroupReadScopeContractTestBase(fixture)
{
    private const string Route = "/api/v1/secrets";
    private const string StaleVersion = "\"000000000000000000000000.1\"";

    // Changes and deletions address the Secret by its name.
    private readonly Dictionary<string, string> _names = [];

    protected override string CollectionRoute => Route;

    protected override string ResourceNotFoundCode => "secrets.not-found";

    protected override bool ListFiltersByResourceGroup => false;

    protected override async Task<string> SeedResourceAsync(
        string tenantId,
        string resourceGroupId,
        string name)
    {
        var secret = SecretFactory.Create(
            ObjectId.GenerateNewId().ToString(),
            tenantId,
            resourceGroupId,
            ObjectId.GenerateNewId().ToString(),
            name,
            "tests",
            ["token"],
            DateTime.UtcNow);
        await Secrets.InsertOneAsync(secret);
        _names.Add(secret.Id, name);
        return secret.Id;
    }

    protected override Task<long> CountResourcesAsync(string tenantId) =>
        Secrets.CountDocumentsAsync(secret => secret.TenantId == tenantId);

    protected override IEnumerable<string> ReadRoutes(string resourceId) =>
    [
        $"{Route}/{resourceId}",
        $"{Route}/{resourceId}/usage",
        $"{Route}/{resourceId}/projections",
    ];

    protected override async Task<string> StoredStateAsync(string tenantId, string resourceId)
    {
        var secret = await Secrets.Find(item => item.TenantId == tenantId && item.Id == resourceId).SingleAsync();
        return $"revision={secret.Revision};version={secret.CurrentVersion};bindings={secret.Bindings.Length};" +
            $"lifecycle={secret.Lifecycle}";
    }

    protected override IEnumerable<GuardedAction> Writes(string resourceId) =>
    [
        ProbeWrite(resourceId),
        new GuardedAction(
            "delete",
            "DELETE",
            $"{Route}/{_names[resourceId]}",
            SecretsPermissions.Delete,
            TenantRole.Member),
        new GuardedAction(
            "update",
            "PUT",
            $"{Route}/{_names[resourceId]}",
            SecretsPermissions.Write,
            TenantRole.Member,
            new { purpose = "changed", keys = new[] { "token" } }),
        Bind(resourceId, "pole/web-service", ObjectId.GenerateNewId().ToString()),
        new GuardedAction(
            "remove binding",
            "DELETE",
            $"{Route}/{_names[resourceId]}/bindings/missing",
            SecretsPermissions.Write,
            TenantRole.Member),
    ];

    // Another version is refused once the caller is authorized; it changes nothing.
    protected override GuardedAction ProbeWrite(string resourceId) => new(
        "supply values",
        "PUT",
        $"{Route}/{_names[resourceId]}/values",
        SecretsPermissions.Write,
        TenantRole.Member,
        new { values = new Dictionary<string, string> { ["token"] = "synthetic" } },
        StaleVersion);

    protected override GuardedAction Create(string resourceGroupId) => new(
        "create",
        "POST",
        Route,
        SecretsPermissions.Write,
        TenantRole.Member,
        new
        {
            resourceGroupId,
            isolationScopeId = ObjectId.GenerateNewId().ToString(),
            name = "scoped-create",
            purpose = "tests",
            values = new Dictionary<string, string> { ["token"] = "synthetic" },
        });

    /// <summary>The list pages by cursor and reports no total; every page holds at most the page size.</summary>
    protected override async Task<IReadOnlyList<string>> ReadAllPagesAsync(string? resourceGroupId, int expectedTotal)
    {
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var route = $"{Route}?pageSize={PageSize}" + (cursor is null ? "" : $"&after={cursor}");
            using var response = await Client.GetAsync(route);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {body}");
            using var document = JsonDocument.Parse(body);
            var ids = document.RootElement
                .GetProperty("items")
                .EnumerateArray()
                .Select(item => item.GetProperty("id").GetString()!)
                .ToArray();
            Assert.InRange(ids.Length, 0, PageSize);
            seen.AddRange(ids);
            cursor = document.RootElement.GetProperty("nextCursor").GetString();
        } while (cursor is not null);

        Assert.Equal(expectedTotal, seen.Count);
        Assert.Equal(seen.Count, seen.Distinct().Count());
        return seen;
    }

    [Fact]
    public async Task Binding_to_a_consumer_in_a_hidden_group_is_the_consumers_not_found()
    {
        GroupAccess.Select(Data.TenantId, VisibleA.Id);
        var consumer = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(Hidden.Id, Data.TenantId, "hidden-consumer", ObjectId.GenerateNewId().ToString()));
        var secret = IdsIn(VisibleA.Id)[0];
        var before = await StoredStateAsync(Data.TenantId, secret);

        var bind = Bind(secret, "pole/web-service", consumer.Id);
        var body = await AssertNotFoundAsync(HttpMethod.Post, bind.Route, bind.Body);

        Assert.Contains("web-services.not-found", body);
        Assert.Equal(before, await StoredStateAsync(Data.TenantId, secret));
    }

    [Fact]
    public async Task Binding_needs_write_access_to_the_consumer_in_its_group()
    {
        GroupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole>
                { [VisibleA.Id] = TenantRole.Member, [VisibleC.Id] = TenantRole.Viewer });
        var consumer = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(VisibleC.Id, Data.TenantId, "read-only-consumer", ObjectId.GenerateNewId().ToString()));
        var secret = IdsIn(VisibleA.Id)[0];
        var before = await StoredStateAsync(Data.TenantId, secret);

        await AssertForbiddenAsync(
            Bind(secret, "pole/web-service", consumer.Id) with
            {
                Permission = WebServicesPermissions.Write,
            });

        Assert.Equal(before, await StoredStateAsync(Data.TenantId, secret));
    }

    /// <summary>A provider-managed credential binds to another consumer only with the managed-binding permission.</summary>
    [Theory]
    [InlineData(TenantRole.Member, false)]
    [InlineData(TenantRole.Admin, true)]
    public async Task Binding_a_provider_managed_credential_needs_the_managed_binding_permission_in_its_group(
        TenantRole role,
        bool allowed)
    {
        GroupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [VisibleA.Id] = role });
        var managed = SecretFactory.Create(
                ObjectId.GenerateNewId().ToString(),
                Data.TenantId,
                VisibleA.Id,
                ObjectId.GenerateNewId().ToString(),
                "administrator-credentials",
                "tests",
                ["password"],
                DateTime.UtcNow) with
            {
                Management = new ProviderManagedSecret(
                    "pole/postgresql",
                    ObjectId.GenerateNewId().ToString(),
                    "credentials",
                    ObjectId.GenerateNewId().ToString(),
                    KubernetesSecretType.Opaque,
                    ManagedSecretSharing.Shareable),
            };
        await Secrets.InsertOneAsync(managed);
        var consumer = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(VisibleA.Id, Data.TenantId, "managed-consumer", ObjectId.GenerateNewId().ToString()));
        var bind = Bind(managed.Id, "pole/web-service", consumer.Id) with
        {
            Permission = SecretsPermissions.ManagedBindingsWrite,
        };

        using var response = await SendAsync(HttpMethod.Post, bind.Route, bind.Body);
        var body = await response.Content.ReadAsStringAsync();

        if (allowed)
            Assert.True(response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.NotFound), body);
        else
        {
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode} {body}");
            Assert.Contains(PermissionRequired, body);
            Assert.Contains(SecretsPermissions.ManagedBindingsWrite, body);
            Assert.Empty((await Secrets.Find(item => item.Id == managed.Id).SingleAsync()).Bindings);
        }
    }

    [Fact]
    public async Task An_unknown_consumer_type_is_a_validation_problem()
    {
        var secret = IdsIn(VisibleA.Id)[0];
        var bind = Bind(secret, "pole/not-a-consumer", ObjectId.GenerateNewId().ToString());

        using var response = await SendAsync(HttpMethod.Post, bind.Route, bind.Body);
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{response.StatusCode} {body}");
        Assert.Contains("Body.ConsumerType", body);
    }

    [Fact]
    public async Task Removing_a_binding_needs_write_access_to_the_stored_consumer()
    {
        GroupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole>
                { [VisibleA.Id] = TenantRole.Member, [VisibleC.Id] = TenantRole.Viewer });
        var (consumer, _) = await Fixture.Database.InsertSeaweedFSAsync(Data.TenantId, VisibleC.Id, "detach-viewer");
        var secret = IdsIn(VisibleA.Id)[0];
        var binding = await AddBindingAsync(secret, "pole/seaweedfs", consumer.Id);
        var before = await StoredStateAsync(Data.TenantId, secret);

        await AssertForbiddenAsync(Remove(_names[secret], binding) with { Permission = SeaweedFSPermissions.Write });

        Assert.Equal(before, await StoredStateAsync(Data.TenantId, secret));
    }

    /// <summary>
    ///     A consumer's cleanup is asynchronous, so its binding may outlive it. Removing it needs only the Secret's
    ///     write permission, and the Secret can then be deleted.
    /// </summary>
    [Fact]
    public async Task A_binding_whose_consumer_is_gone_is_removed_and_the_secret_can_then_be_deleted()
    {
        const string name = "orphaned-binding";
        var created = await Client.PostAsJsonAsync(
            Route,
            new
            {
                resourceGroupId = VisibleA.Id,
                isolationScopeId = VisibleA.DefaultIsolationScopeId,
                name,
                purpose = "tests",
                values = new Dictionary<string, string> { ["token"] = "synthetic" },
            });
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var secret = (await created.Content.ReadFromJsonAsync<SecretMetadata>())!.Id;
        var binding = await AddBindingAsync(secret, "pole/redis", ObjectId.GenerateNewId().ToString());

        using (var refused = await Client.DeleteAsync($"{Route}/{name}"))
            Assert.True(
                refused.StatusCode == HttpStatusCode.Conflict,
                $"{refused.StatusCode} {await refused.Content.ReadAsStringAsync()}");
        using (var removed = await Client.DeleteAsync($"{Route}/{name}/bindings/{binding}"))
            Assert.True(
                removed.StatusCode == HttpStatusCode.NoContent,
                $"{removed.StatusCode} {await removed.Content.ReadAsStringAsync()}");
        using (var deleted = await Client.DeleteAsync($"{Route}/{name}"))
            Assert.True(
                deleted.StatusCode == HttpStatusCode.NoContent,
                $"{deleted.StatusCode} {await deleted.Content.ReadAsStringAsync()}");
    }

    /// <summary>The owner binding of a SeaweedFS credential changes only through the instance, as before targets.</summary>
    [Fact]
    public async Task The_owner_binding_of_a_seaweedfs_credential_is_managed_by_its_provider()
    {
        var (owner, _) = await Fixture.Database.InsertSeaweedFSAsync(Data.TenantId, VisibleA.Id, "credential-owner");
        var bindingId = ObjectId.GenerateNewId().ToString();
        var managed = SecretFactory.Create(
                ObjectId.GenerateNewId().ToString(),
                Data.TenantId,
                VisibleA.Id,
                ObjectId.GenerateNewId().ToString(),
                "seaweedfs-admin",
                "tests",
                ["accessKey"],
                DateTime.UtcNow) with
            {
                Management = new ProviderManagedSecret(
                    "pole/seaweedfs",
                    owner.Id,
                    "admin",
                    bindingId,
                    KubernetesSecretType.Opaque,
                    ManagedSecretSharing.Shareable),
            };
        await Secrets.InsertOneAsync(managed);
        await AddBindingAsync(managed.Id, "pole/seaweedfs", owner.Id, bindingId);

        using var response = await Client.DeleteAsync($"{Route}/{managed.Name}/bindings/{bindingId}");
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{response.StatusCode} {body}");
        Assert.Contains("secrets.managed-by-provider", body);
        Assert.Single((await Secrets.Find(item => item.Id == managed.Id).SingleAsync()).Bindings);
    }

    private async Task<string> AddBindingAsync(
        string secretId,
        string consumerType,
        string consumerId,
        string? bindingId = null)
    {
        var binding = SecretBinding.Create(
            bindingId ?? ObjectId.GenerateNewId().ToString(),
            consumerType,
            consumerId,
            new AllSecretDeployments(),
            []);
        await Secrets.UpdateOneAsync(
            item => item.Id == secretId,
            Builders<Secret>.Update.Push(item => item.Bindings, binding));
        return binding.Id;
    }

    /// <summary>A binding without a chosen name has its ID as its name.</summary>
    private static GuardedAction Remove(string secret, string binding) => new(
        "remove binding",
        "DELETE",
        $"{Route}/{secret}/bindings/{binding}",
        SecretsPermissions.Write,
        TenantRole.Member);

    private IMongoCollection<Secret> Secrets => Fixture.Database.GetCollection<Secret>("Secrets");

    private static GuardedAction Bind(
        string secretId,
        string consumerType,
        string consumerId) => new(
        "bind",
        "POST",
        $"{Route}/{secretId}/bindings",
        SecretsPermissions.Write,
        TenantRole.Member,
        new { consumerType, consumerId, allDeployments = true, deploymentIds = Array.Empty<string>() });
}
