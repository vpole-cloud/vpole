// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Secrets.Application.Endpoints;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Migrations;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Secrets;

/// <summary>The Secrets that one resource may use: only its own bindings, and only for a caller who may see it.</summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class ConsumerSecretBindingsApiTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string WebService = "pole/web-service";
    private readonly TestResourceGroupAccess groupAccess = new();

    protected override void ConfigureTestServices(IServiceCollection services) => groupAccess.ReplaceIn(services);

    [Fact]
    public async Task The_list_has_only_the_bindings_of_the_consumer_with_their_state()
    {
        var group = await InsertGroupAsync("apps");
        var consumer = await InsertConsumerAsync(group, "checkout");
        var other = await InsertConsumerAsync(group, "reports");
        var used = Bind(NewSecret(group, "payments"), consumer, ("token", "PAYMENT_TOKEN"));
        used = Bind(used, other);
        var elsewhere = Bind(NewSecret(group, "mail"), other);
        await Secrets.InsertManyAsync([used, elsewhere]);
        await Projections.InsertManyAsync(
        [
            Project(used, used.Bindings[0]).Applied(),
            Project(used, used.Bindings[1]).Failed("NamespaceMissing"),
        ]);

        using var page = await ReadAsync(consumer);

        var item = Assert.Single(page.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(used.Id, item.GetProperty("secret").GetProperty("id").GetString());
        Assert.Equal("payments", item.GetProperty("secret").GetProperty("name").GetString());
        var binding = item.GetProperty("binding");
        Assert.Equal(used.Bindings[0].Id, binding.GetProperty("id").GetString());
        Assert.Equal(consumer, binding.GetProperty("consumerId").GetString());
        Assert.Equal("PAYMENT_TOKEN", binding.GetProperty("keyMappings").GetProperty("token").GetString());
        var projection = Assert.Single(item.GetProperty("projections").EnumerateArray());
        Assert.Equal("Ready", projection.GetProperty("health").GetString());
        Assert.Equal(JsonValueKind.Null, page.RootElement.GetProperty("nextCursor").ValueKind);
        Assert.DoesNotContain(other, page.RootElement.GetRawText());
    }

    [Fact]
    public async Task Pages_hold_every_Secret_once()
    {
        var group = await InsertGroupAsync("apps");
        var consumer = await InsertConsumerAsync(group, "checkout");
        var secrets = Enumerable.Range(0, 5)
            .Select(index => Bind(NewSecret(group, $"secret-{index}"), consumer))
            .ToArray();
        await Secrets.InsertManyAsync(secrets);
        await Secrets.InsertOneAsync(NewSecret(group, "unused"));

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            using var page = await ReadAsync(consumer, "&pageSize=2" + (cursor is null ? "" : $"&after={cursor}"));
            var ids = page.RootElement
                .GetProperty("items")
                .EnumerateArray()
                .Select(item => item.GetProperty("secret").GetProperty("id").GetString()!)
                .ToArray();
            Assert.InRange(ids.Length, 1, 2);
            seen.AddRange(ids);
            cursor = page.RootElement.GetProperty("nextCursor").GetString();
            pages++;
        } while (cursor is not null);

        Assert.Equal(3, pages);
        Assert.Equal(secrets.Select(secret => secret.Id).Order(), seen);
    }

    /// <summary>Hidden, foreign and missing consumers get the same answer, so it does not say that one exists.</summary>
    [Fact]
    public async Task A_consumer_that_the_caller_may_not_see_is_not_found()
    {
        var visible = await InsertGroupAsync("visible");
        var hidden = await InsertGroupAsync("hidden");
        var shown = await InsertConsumerAsync(visible, "shown");
        var concealed = await InsertConsumerAsync(hidden, "concealed");
        var otherTenant = ObjectId.GenerateNewId().ToString();
        var abroad = await Fixture.DbContext.InsertResourceGroupAsync(
            Data.SeedResourceGroup("abroad", tenantId: otherTenant));
        var foreign = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(abroad.Id, otherTenant, "foreign", ObjectId.GenerateNewId().ToString()));
        await Secrets.InsertManyAsync(
        [
            Bind(NewSecret(hidden, "private-name"), concealed),
            Bind(NewSecret(abroad, "private-name"), foreign.Id) with { TenantId = otherTenant },
        ]);
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visible.Id] = TenantRole.Viewer });

        using (var page = await ReadAsync(shown))
            Assert.Empty(page.RootElement.GetProperty("items").EnumerateArray());
        foreach (var id in new[] { concealed, foreign.Id, ObjectId.GenerateNewId().ToString() })
        {
            using var response = await Client.GetAsync(Route(WebService, id));
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{response.StatusCode} {body}");
            Assert.Contains("web-services.not-found", body);
            Assert.DoesNotContain("private-name", body);
        }
    }

    /// <summary>No command can create such a binding. The read still must not show a Secret of a hidden group.</summary>
    [Fact]
    public async Task A_Secret_of_a_group_that_the_caller_may_not_see_is_left_out()
    {
        var visible = await InsertGroupAsync("visible");
        var hidden = await InsertGroupAsync("hidden");
        var consumer = await InsertConsumerAsync(visible, "checkout");
        await Secrets.InsertOneAsync(Bind(NewSecret(hidden, "private-name"), consumer));
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visible.Id] = TenantRole.Viewer });

        using var page = await ReadAsync(consumer);

        Assert.Empty(page.RootElement.GetProperty("items").EnumerateArray());
        Assert.DoesNotContain("private-name", page.RootElement.GetRawText());
    }

    /// <summary>
    ///     Every role that may read Secrets may read their consumers today, so no request can show that both are checked.
    /// </summary>
    [Fact]
    public void The_caller_also_needs_to_read_the_consumer()
    {
        var consumer = ObjectId.GenerateNewId().ToString();
        ITenantMultiResourceOperation request = new ListConsumerSecretBindingsRequest(
            WebService,
            consumer,
            null,
            null,
            Data.TenantId);

        Assert.Equal(
            ResourceTarget.Named(WebService, consumer, ResourceAccess.Read, "consumerType"),
            Assert.Single(request.AdditionalTargets));
    }

    /// <summary>How the console finds the password of a database without reading every Secret.</summary>
    [Fact]
    public async Task The_credentials_of_one_resource_are_found_by_their_owner()
    {
        var visible = await InsertGroupAsync("visible");
        var hidden = await InsertGroupAsync("hidden");
        const string database = "pole/postgresql";
        var owner = ObjectId.GenerateNewId().ToString();
        var concealed = ObjectId.GenerateNewId().ToString();
        var credential = Manage(NewSecret(visible, "orders-credential"), database, owner);
        await Secrets.InsertManyAsync(
        [
            credential,
            Manage(NewSecret(visible, "other-credential"), database, ObjectId.GenerateNewId().ToString()),
            // Two types never share an ID; the type still has to match.
            Manage(NewSecret(visible, "other-type"), "pole/redis", owner),
            Manage(NewSecret(hidden, "private-name"), database, concealed),
            NewSecret(visible, "by-hand"),
        ]);
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visible.Id] = TenantRole.Viewer });

        var page = await Client.GetFromJsonAsync<SecretPage>(OwnedBy(database, owner));
        var foreign = await Client.GetFromJsonAsync<SecretPage>(OwnedBy(database, concealed));

        Assert.Equal(credential.Id, Assert.Single(page!.Items).Id);
        Assert.Empty(foreign!.Items);
        foreach (var query in new[] { $"ownerId={owner}", $"ownerType={database}", $"ownerType=x&ownerId={owner}" })
        {
            using var refused = await Client.GetAsync("/api/v1/secrets/?" + query);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
    }

    [Theory]
    [InlineData("pole/not-a-consumer", "", "consumerType")]
    [InlineData("not a type", "", "ConsumerType")]
    [InlineData(WebService, "&pageSize=201", "PageSize")]
    [InlineData(WebService, "&after=not-an-id", "After")]
    public async Task An_invalid_query_is_a_validation_problem(
        string type,
        string query,
        string field)
    {
        var consumer = await InsertConsumerAsync(await InsertGroupAsync("apps"), "checkout");

        using var response = await Client.GetAsync(Route(type, consumer) + query);
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{response.StatusCode} {body}");
        Assert.Contains(field, body, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<JsonDocument> ReadAsync(string consumer, string query = "")
    {
        using var response = await Client.GetAsync(Route(WebService, consumer) + query);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode} {body}");
        return JsonDocument.Parse(body);
    }

    private static string OwnedBy(string type, string owner) =>
        $"/api/v1/secrets/?ownerType={Uri.EscapeDataString(type)}&ownerId={owner}";

    private static Secret Manage(
        Secret secret,
        string type,
        string owner) => secret with
    {
        Management = new ProviderManagedSecret(
            type,
            owner,
            "bootstrap",
            ObjectId.GenerateNewId().ToString(),
            KubernetesSecretType.BasicAuthentication,
            ManagedSecretSharing.Shareable),
    };

    private static string Route(string type, string consumer) =>
        $"/api/v1/secret-bindings?consumerType={Uri.EscapeDataString(type)}&consumerId={consumer}";

    private Task<ResourceGroup> InsertGroupAsync(string name) =>
        Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup(name));

    private async Task<string> InsertConsumerAsync(ResourceGroup group, string name) =>
        (await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(group.Id, Data.TenantId, name, ObjectId.GenerateNewId().ToString()))).Id;

    private Secret NewSecret(ResourceGroup group, string name) => SecretFactory.Create(
        ObjectId.GenerateNewId().ToString(),
        Data.TenantId,
        group.Id,
        group.DefaultIsolationScopeId,
        name,
        "tests",
        ["token"],
        DateTime.UtcNow);

    private static Secret Bind(
        Secret secret,
        string consumer,
        params (string Key, string Name)[] mapping) => secret with
    {
        Bindings = secret.Bindings.Add(
            SecretBinding.Create(
                ObjectId.GenerateNewId().ToString(),
                WebService,
                consumer,
                new AllSecretDeployments(),
                mapping.ToImmutableDictionary(item => item.Key, item => item.Name))),
    };

    private static SecretProjection Project(Secret secret, SecretBinding binding) => SecretProjectionFactory.Create(
        secret,
        binding,
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        "tests");

    private IMongoCollection<Secret> Secrets => Fixture.Database.GetCollection<Secret>("Secrets");

    private IMongoCollection<SecretProjection> Projections =>
        Fixture.Database.GetCollection<SecretProjection>("SecretProjections");
}

[Collection(IntegrationTestCollection.Global2)]
public sealed class ConsumerSecretBindingsIndexTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    [Fact]
    public async Task The_Secrets_of_a_consumer_are_found_through_the_consumer_index()
    {
        await new SecretIndexesMigration().Up(Database);
        var tenant = ObjectId.GenerateNewId().ToString();
        var group = ObjectId.GenerateNewId().ToString();
        var consumer = ObjectId.GenerateNewId().ToString();
        await Database.GetCollection<Secret>("Secrets")
            .InsertManyAsync(
                Enumerable.Range(0, 200)
                    .Select(index => SecretFactory.Create(
                            ObjectId.GenerateNewId().ToString(),
                            tenant,
                            group,
                            ObjectId.GenerateNewId().ToString(),
                            $"secret-{index}",
                            "tests",
                            ["token"],
                            DateTime.UtcNow) with
                        {
                            Bindings =
                            [
                                SecretBinding.Create(
                                    ObjectId.GenerateNewId().ToString(),
                                    "pole/web-service",
                                    index < 3 ? consumer : ObjectId.GenerateNewId().ToString(),
                                    new AllSecretDeployments(),
                                    []),
                            ],
                        }));
        var filter = (Builders<Secret>.Filter.ForReadScope(TenantReadScope.SelectedGroups(tenant, [group])) &
            Builders<Secret>.Filter.ElemMatch(
                secret => secret.Bindings,
                binding => binding.Consumer.ResourceType == "pole/web-service" &&
                    binding.Consumer.ResourceId == consumer)).Render(
            new RenderArgs<Secret>(BsonSerializer.LookupSerializer<Secret>(), BsonSerializer.SerializerRegistry));

        var plan = await Database.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                ["explain"] = new BsonDocument
                {
                    ["find"] = "Secrets",
                    ["filter"] = filter,
                    ["sort"] = new BsonDocument("_id", 1),
                    ["limit"] = 51,
                },
                ["verbosity"] = "executionStats",
            });

        Assert.Contains("Bindings.Consumer.ResourceId", plan["queryPlanner"]["winningPlan"].ToJson());
        Assert.Equal(3, plan["executionStats"]["totalDocsExamined"].ToInt64());
    }
}
