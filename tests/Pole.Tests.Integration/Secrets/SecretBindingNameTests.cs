// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Secrets;

/// <summary>The database, not only a query before the write, keeps the name of a binding unique in the tenant.</summary>
[Collection(IntegrationTestCollection.Tenant4)]
public sealed class SecretBindingNameTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private IMongoCollection<Secret> Secrets => Fixture.Database.GetCollection<Secret>("Secrets");

    private static string Id() => ObjectId.GenerateNewId().ToString();

    [Fact]
    public async Task Concurrent_bindings_of_two_secrets_take_a_name_once()
    {
        var secrets = new[] { await InsertAsync(Data.TenantId, "first"), await InsertAsync(Data.TenantId, "second") };

        var failures = await Task.WhenAll(
            secrets.Select(secret => Record.ExceptionAsync(() => BindAsync(secret, "database-access"))));

        var refused = Assert.IsType<MongoWriteException>(Assert.Single(failures, failure => failure is not null));
        Assert.Equal(ServerErrorCategory.DuplicateKey, refused.WriteError.Category);
        Assert.Contains("UX_Secrets_Tenant_BindingName", refused.Message);
        var stored = await Secrets.Find(secret => secret.TenantId == Data.TenantId).ToListAsync();
        Assert.Equal("database-access", Assert.Single(stored.SelectMany(secret => secret.Bindings)).Name);
    }

    [Fact]
    public async Task Secrets_without_bindings_generated_names_and_other_tenants_do_not_collide()
    {
        var first = await InsertAsync(Data.TenantId, "first");
        var second = await InsertAsync(Data.TenantId, "second");
        await InsertAsync(Data.TenantId, "without-bindings");
        await InsertAsync(Data.TenantId, "without-bindings-either");
        var foreign = await InsertAsync(Id(), "first");

        first = await BindAsync(first, "database-access");
        await BindAsync(foreign, "database-access");
        await BindAsync(first, null);
        await BindAsync(second, null);

        // Removing the binding releases its name.
        await Secrets.UpdateOneAsync(
            secret => secret.Id == first.Id,
            Builders<Secret>.Update.PullFilter(
                secret => secret.Bindings,
                Builders<SecretBinding>.Filter.Eq(binding => binding.Name, "database-access")));
        var stored = await Secrets.Find(secret => secret.Id == second.Id).SingleAsync();
        await BindAsync(stored, "database-access");
    }

    private async Task<Secret> InsertAsync(string tenant, string name)
    {
        var secret = SecretFactory.CreateMetadata(
            Id(),
            tenant,
            Id(),
            Id(),
            name,
            "tests",
            ["password"],
            DateTime.UtcNow);
        await Secrets.InsertOneAsync(secret);
        return secret;
    }

    private async Task<Secret> BindAsync(Secret secret, string? name)
    {
        var binding = SecretBinding.Create(Id(), "pole/web-service", Id(), new AllSecretDeployments(), []);
        var bound = secret.Bind(name is null ? binding : binding with { Name = name }, DateTime.UtcNow);
        await Secrets.ReplaceOneAsync(item => item.Id == secret.Id, bound);
        return bound;
    }
}
