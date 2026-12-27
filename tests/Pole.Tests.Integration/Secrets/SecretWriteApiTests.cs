// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.GitOps;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Secrets;

/// <summary>Changes of a Secret by its name: which version they need, what each refusal says, and that none has a value.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class SecretWriteApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string Route = "/api/v1/secrets";
    private const string Name = "payments";
    private const string Key = "password";
    private const string Marker = SecretLeakProbe.Marker;

    private readonly SecretLeakProbe _leaks = new();
    private readonly Ownership _git = new();
    private bool _failStoring;

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Scoped<IGitOwnership>(_ => _git));
        services.AddLogging(builder => builder.AddProvider(_leaks).AddFilter<SecretLeakProbe>(null, LogLevel.Trace));
        var store = services.Last(item => item.ServiceType == typeof(StoreSecretChange)).ImplementationFactory!;
        services.Replace(
            ServiceDescriptor.Scoped<StoreSecretChange>(provider => (
                    session, secret,
                    change, token) =>
                _failStoring
                    ? throw new InvalidOperationException("Injected failure.")
                    : ((StoreSecretChange)store(provider))(session, secret, change, token)));
    }

    [Theory]
    [InlineData(null, 428, "secrets.version-required")]
    [InlineData("*", 428, "secrets.version-required")]
    [InlineData("not a tag", 412, "secrets.version-changed")]
    [InlineData("\"000000000000000000000000.1\"", 412, "secrets.version-changed")]
    public async Task Values_need_the_version_that_they_replace(
        string? ifMatch,
        int status,
        string code)
    {
        var secret = await InsertAsync();

        using var response = await Client.SupplySecretValuesAsync(Name, ifMatch, [(Key, Marker)]);

        await AssertProblemAsync(response, status, code);
        var stored = await StoredAsync();
        Assert.Equal((secret.Revision, secret.CurrentVersion), (stored.Revision, stored.CurrentVersion));
    }

    [Fact]
    public async Task Each_version_accepts_values_once()
    {
        await InsertAsync();
        using var read = await ReadAsync();
        var tag = read.Headers.ETag!.ToString();

        using var supplied = await Client.SupplySecretValuesAsync(Name, tag, [(Key, Marker), ("user", Marker)]);
        using var repeated = await Client.SupplySecretValuesAsync(Name, tag, [(Key, Marker)]);

        Assert.True(supplied.StatusCode == HttpStatusCode.OK, await supplied.Content.ReadAsStringAsync());
        await AssertProblemAsync(repeated, 412, "secrets.version-changed");
        var stored = await StoredAsync();
        Assert.Equal([Key, "user"], stored.KeyNames.Order());
        using var saved = JsonDocument.Parse(await supplied.Content.ReadAsStringAsync());
        Assert.Equal(["id", "revision"], saved.RootElement.EnumerateObject().Select(item => item.Name));
        Assert.Equal(stored.Revision, saved.RootElement.GetProperty("revision").GetInt64());
        using var next = await ReadAsync();
        Assert.Equal($"\"{stored.Id}.{stored.Revision}\"", next.Headers.ETag!.ToString());
    }

    [Fact]
    public async Task Other_changes_accept_a_version_and_work_without_one()
    {
        var secret = await InsertAsync(Bound("access"));
        const string stale = "\"000000000000000000000000.1\"";
        var update = new { purpose = "changed", keys = new[] { Key, "user" } };
        foreach (var (method, route, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Put, Name, update),
                     (HttpMethod.Delete, $"{Name}/bindings/access", null),
                     (HttpMethod.Delete, Name, null),
                 })
            using (var refused = await SendAsync(method, route, body, stale))
                await AssertProblemAsync(refused, 412, "secrets.version-changed");
        Assert.Equal(secret.Revision, (await StoredAsync()).Revision);

        using (var updated = await SendAsync(HttpMethod.Put, Name, update))
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var stored = await StoredAsync();
        Assert.Equal("changed", stored.Purpose);
        Assert.Equal([Key, "user"], stored.KeyNames.Order());
        using (var bound = await SendAsync(HttpMethod.Delete, Name))
            await AssertProblemAsync(bound, 409, "secrets.bindings-remain");
        using (var removed = await SendAsync(HttpMethod.Delete, $"{Name}/bindings/access"))
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        using (var repeated = await SendAsync(HttpMethod.Delete, $"{Name}/bindings/access"))
            await AssertProblemAsync(repeated, 404, "secrets.binding-not-found");
        using (var deleted = await SendAsync(HttpMethod.Delete, Name))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using (var gone = await SendAsync(HttpMethod.Delete, Name))
            await AssertProblemAsync(gone, 404, "secrets.not-found");
    }

    /// <summary>The user must know which binding to change; the answer names it, and never a value.</summary>
    [Fact]
    public async Task A_refusal_names_the_key_and_the_binding_that_uses_it()
    {
        await InsertAsync(Bound("access", (Key, "PASSWORD")));

        using var values = await SupplyAsync(("user", Marker));
        using var update = await SendAsync(HttpMethod.Put, Name, new { purpose = "", keys = new[] { "user" } });

        foreach (var response in new[] { values, update })
        {
            var problem = await AssertProblemAsync(response, 409, "secrets.mapped-keys-required");
            var use = Assert.Single(problem.GetProperty("uses").EnumerateArray());
            Assert.Equal(Key, use.GetProperty("key").GetString());
            Assert.Equal("access", use.GetProperty("binding").GetString());
        }
    }

    [Fact]
    public async Task A_provider_managed_Secret_changes_only_through_its_owner()
    {
        var binding = Bound("owner");
        await InsertAsync(binding);
        await Secrets.UpdateOneAsync(
            item => item.Name == Name,
            Builders<Secret>.Update.Set(
                item => item.Management,
                new ProviderManagedSecret(
                    binding.Consumer.ResourceType,
                    binding.Consumer.ResourceId,
                    "credentials",
                    binding.Id,
                    KubernetesSecretType.Opaque,
                    ManagedSecretSharing.Shareable)));

        foreach (var response in await EveryChangeAsync("owner"))
            using (response)
                await AssertProblemAsync(response, 409, "secrets.managed-by-provider");
    }

    /// <summary>Git owns the configuration. Its Secret still gets the values from a user.</summary>
    [Fact]
    public async Task A_Secret_that_Git_owns_accepts_only_values()
    {
        await InsertAsync(Bound("access"));
        _git.OwnsAll = true;

        var responses = await EveryChangeAsync("access");

        Assert.Equal(HttpStatusCode.OK, responses[0].StatusCode);
        foreach (var response in responses[1..])
            await AssertProblemAsync(response, 409, "secrets.git-owned");
        foreach (var response in responses)
            response.Dispose();
    }

    /// <summary>Every refusal names what to correct and leaves the Secret unchanged.</summary>
    [Fact]
    public async Task A_new_binding_has_a_name_and_a_named_consumer()
    {
        var secret = await InsertAsync();
        var consumer = new { kind = "WebService", name = await InsertConsumerAsync(secret.ResourceGroupId) };
        const string route = $"{Name}/bindings";
        var binding = new { name = "access", consumer, keyMappings = new { password = "APP_PASSWORD" } };

        foreach (var (body, field) in new (object, string)[]
                 {
                     (new { consumer }, "Name"),
                     (new { name = new string('a', 31), consumer }, "Name"),
                     (new { name = "access" }, "Consumer"),
                     (new { name = "access", consumer = new { kind = "Unknown", name = "api" } }, "consumer.kind"),
                 })
            using (var invalid = await SendAsync(HttpMethod.Post, route, body))
            {
                var text = await invalid.Content.ReadAsStringAsync();
                Assert.True(invalid.StatusCode == HttpStatusCode.BadRequest, $"{invalid.StatusCode} {text}");
                using var problem = JsonDocument.Parse(text);
                Assert.Contains(
                    problem.RootElement.GetProperty("errors").EnumerateObject(),
                    error => error.Name.Equals(field, StringComparison.OrdinalIgnoreCase));
            }

        using (var missing = await SendAsync(
                   HttpMethod.Post,
                   route,
                   new { name = "access", consumer = new { kind = "WebService", name = "missing" } }))
            await AssertProblemAsync(missing, 404, "web-services.not-found");
        using (var unsupported = await SendAsync(
                   HttpMethod.Post,
                   route,
                   new { name = "access", consumer = new { kind = "Secret", name = Name } }))
            await AssertProblemAsync(unsupported, 422, "secrets.consumer-unsupported");
        using (var stale = await SendAsync(HttpMethod.Post, route, binding, "\"000000000000000000000000.1\""))
            await AssertProblemAsync(stale, 412, "secrets.version-changed");
        using (var unknown = await SendAsync(
                   HttpMethod.Post,
                   route,
                   new { name = "access", consumer, keyMappings = new { other = "OTHER" } }))
        {
            var problem = await AssertProblemAsync(unknown, 409, "secrets.unknown-keys");
            Assert.Equal("other", Assert.Single(problem.GetProperty("keys").EnumerateArray()).GetString());
        }

        Assert.Equal(secret.Revision, (await StoredAsync()).Revision);

        using (var bound = await SendAsync(HttpMethod.Post, route, binding))
            Assert.True(bound.StatusCode == HttpStatusCode.OK, await bound.Content.ReadAsStringAsync());
        using (var again = await SendAsync(HttpMethod.Post, route, new { name = "second", consumer }))
            await AssertProblemAsync(again, 409, "secrets.consumer-already-bound");

        var stored = Assert.Single((await StoredAsync()).Bindings);
        Assert.Equal("access", stored.Name);
        Assert.IsType<AllSecretDeployments>(stored.Selection);
        Assert.Equal("APP_PASSWORD", Assert.Single(stored.KeyMappings).Value);
    }

    /// <summary>So whoever reads the Secret may read each resource that the name of a binding mentions.</summary>
    [Fact]
    public async Task A_resource_of_another_group_never_gets_the_Secret()
    {
        await InsertAsync();
        var elsewhere = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("elsewhere"));
        var consumer = new { kind = "WebService", name = await InsertConsumerAsync(elsewhere.Id) };

        using var refused = await SendAsync(HttpMethod.Post, $"{Name}/bindings", new { name = "access", consumer });

        await AssertProblemAsync(refused, 422, "secrets.consumer-unavailable");
        Assert.Empty((await StoredAsync()).Bindings);
    }

    /// <summary>Names of bindings are unique in the tenant, like in manifests.</summary>
    [Fact]
    public async Task A_binding_name_belongs_to_one_Secret_of_the_tenant()
    {
        var secret = await InsertAsync();
        await Secrets.InsertOneAsync(
            SecretFactory.Create(
                    ObjectId.GenerateNewId().ToString(),
                    Data.TenantId,
                    secret.ResourceGroupId,
                    secret.IsolationScopeId,
                    "another",
                    "tests",
                    [Key],
                    DateTime.UtcNow) with
                {
                    Bindings = [Bound("access")],
                });
        var consumer = new { kind = "WebService", name = await InsertConsumerAsync(secret.ResourceGroupId) };

        using var taken = await SendAsync(HttpMethod.Post, $"{Name}/bindings", new { name = "access", consumer });

        await AssertProblemAsync(taken, 409, "secrets.binding-name-taken");
        Assert.Empty((await StoredAsync()).Bindings);
    }

    /// <summary>A body that cannot be read never reaches a validator, so the framework writes the answer and the log.</summary>
    [Fact]
    public async Task No_answer_log_or_document_contains_a_value()
    {
        await InsertAsync(Bound("access", (Key, "PASSWORD")));
        List<object?> answers = [];

        async Task RecordAsync(HttpResponseMessage response, HttpStatusCode expected)
        {
            using (response)
            {
                var body = await response.Content.ReadAsStringAsync();
                Assert.True(response.StatusCode == expected, $"{response.StatusCode} {body}");
                answers.Add($"{response.Headers} {body}");
            }
        }

        await RecordAsync(await SupplyAsync((Key, Marker)), HttpStatusCode.OK);
        await RecordAsync(await SupplyAsync(("user", Marker)), HttpStatusCode.Conflict);
        await RecordAsync(await SupplyAsync(($"{Marker} is no key", Marker)), HttpStatusCode.BadRequest);
        await RecordAsync(
            await SupplyAsync((Key, Marker + new string('x', SecretValues.MaximumTotalBytes))),
            HttpStatusCode.BadRequest);
        await RecordAsync(
            await Client.SupplySecretValuesAsync(Name, null, [(Key, Marker)]),
            HttpStatusCode.PreconditionRequired);
        await RecordAsync(
            await Client.SupplySecretValuesAsync("missing", "\"a.1\"", [(Key, Marker)]),
            HttpStatusCode.NotFound);
        foreach (var body in new[]
                 {
                     $$$"""{"values":{"password":"{{{Marker}}}" """,
                     $$$"""{"values":{"password":{{{Marker}}}}}""",
                     $$$"""{"values":{"password":["{{{Marker}}}"]}}""",
                     $$$"""{"values":"{{{Marker}}}"}""",
                     $"\"{Marker}\"",
                     Marker,
                 })
            await RecordAsync(await SendRawAsync(body, "application/json"), HttpStatusCode.BadRequest);
        await RecordAsync(await SendRawAsync(Marker, "text/plain"), HttpStatusCode.UnsupportedMediaType);
        _failStoring = true;
        await RecordAsync(await SupplyAsync((Key, Marker)), HttpStatusCode.InternalServerError);
        _failStoring = false;
        using (var read = await ReadAsync())
            answers.Add(await read.Content.ReadAsStringAsync());

        Assert.Contains(_leaks.Lines, line => line.Contains("Injected failure.", StringComparison.Ordinal));
        Assert.Contains(_leaks.Lines, line => line.Contains("JSON", StringComparison.Ordinal));
        await _leaks.AssertNoneAsync(
            Fixture.Database,
            answers,
            "log",
            "Secrets",
            "SecretVersions",
            "OutboxMessages",
            "TenantAuditRecords");
    }

    /// <summary>Values first, then the configuration, the binding and the Secret itself.</summary>
    private async Task<HttpResponseMessage[]> EveryChangeAsync(string binding) =>
    [
        await SupplyAsync((Key, Marker)),
        await SendAsync(HttpMethod.Put, Name, new { purpose = "changed", keys = new[] { Key } }),
        await SendAsync(HttpMethod.Delete, $"{Name}/bindings/{binding}"),
        await SendAsync(HttpMethod.Delete, Name),
    ];

    private async Task<Secret> InsertAsync(params SecretBinding[] bindings)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("apps"));
        await Secrets.InsertOneAsync(
            SecretFactory.Create(
                    ObjectId.GenerateNewId().ToString(),
                    Data.TenantId,
                    group.Id,
                    group.DefaultIsolationScopeId,
                    Name,
                    "tests",
                    [Key],
                    DateTime.UtcNow) with
                {
                    Bindings = [.. bindings],
                });
        return await StoredAsync();
    }

    private async Task<string> InsertConsumerAsync(string resourceGroupId)
    {
        var service = Data.CreateWebServiceRequest(resourceGroupId).Body;
        using var response = await Client.PostAsJsonAsync("/api/v1/web-services/", service);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        return service.Name;
    }

    /// <summary>A binding whose consumer is gone, so that only the Secret decides.</summary>
    private static SecretBinding Bound(string name, params (string Key, string Target)[] mappings) =>
        SecretBinding.Create(
                ObjectId.GenerateNewId().ToString(),
                "pole/web-service",
                ObjectId.GenerateNewId().ToString(),
                new AllSecretDeployments(),
                mappings.ToDictionary(item => item.Key, item => item.Target)) with
            {
                Name = name,
            };

    private async Task<HttpResponseMessage> SupplyAsync(params (string Key, string Value)[] values) =>
        await Client.SupplySecretValuesAsync((await StoredAsync()).Id, values);

    private async Task<HttpResponseMessage> ReadAsync() => await Client.GetAsync($"{Route}/{(await StoredAsync()).Id}");

    private async Task<HttpResponseMessage> SendRawAsync(string body, string mediaType)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{Route}/{Name}/values");
        request.Content = new StringContent(body, Encoding.UTF8, mediaType);
        request.Headers.TryAddWithoutValidation(ResourceETag.IfMatch, "\"a.1\"");
        return await Client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string route,
        object? body = null,
        string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, $"{Route}/{route}");
        if (body is not null)
            request.Content = System.Net.Http.Json.JsonContent.Create(body);
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation(ResourceETag.IfMatch, ifMatch);
        return await Client.SendAsync(request);
    }

    private static async Task<JsonElement> AssertProblemAsync(
        HttpResponseMessage response,
        int status,
        string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True((int)response.StatusCode == status, $"{response.StatusCode} {body}");
        using var problem = JsonDocument.Parse(body);
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
        return problem.RootElement.Clone();
    }

    private IMongoCollection<Secret> Secrets => Fixture.Database.GetCollection<Secret>("Secrets");

    private Task<Secret> StoredAsync() => Secrets.Find(item => item.Name == Name).SingleAsync();

    private sealed class Ownership : IGitOwnership
    {
        public bool OwnsAll { get; set; }

        public Task<bool> AllowsApplyAsync(
            GitOwnedResourceRequest resource,
            IClientSessionHandle session,
            CancellationToken cancellationToken) => Task.FromResult(!OwnsAll);

        public Task<bool> AllowsRemovalAsync(
            GitOwnedResourceRequest resource,
            IClientSessionHandle session,
            CancellationToken cancellationToken) => Task.FromResult(!OwnsAll);
    }
}
