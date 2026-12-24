// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Encryption;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.Secrets;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed class ConsumerConfigurationHashTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const string SecretId = "507f1f77bcf86cd799439041";
    private static readonly ResourceTypeId Consumer = ResourceTypeId.Create("pole/web-service");

    private readonly RotationEncryptionScope _encryption = RotationEncryptionScope.Create();
    private readonly Dictionary<long, Dictionary<string, string>> _versions = new()
    {
        [1] = new Dictionary<string, string> { ["token"] = "first", ["other"] = "unused" },
    };

    private IMongoCollection<ConfigurationHashKey> Keys =>
        Fixture.Database.GetCollection<ConfigurationHashKey>("ConfigurationHashKeys");

    [Fact]
    public async Task Hash_changes_with_every_name_and_value_and_stays_otherwise()
    {
        _versions[2] = new Dictionary<string, string> { ["token"] = "second", ["other"] = "unused" };
        _versions[3] = new Dictionary<string, string> { ["token"] = "second", ["other"] = "changed" };
        var original = await HashAsync(Request());

        Assert.Matches("^[0-9a-f]{64}$", original);
        Assert.Equal(original, await HashAsync(Request()));
        string[] different =
        [
            original,
            await HashAsync(Request(version: 2)),
            await HashAsync(Request(secretName: "RENAMED")),
            await HashAsync(Request(plain: [("MODE", "other")])),
            await HashAsync(Request(plain: [("OTHER", "test")])),
            await HashAsync(Request(plain: [])),
            await HashAsync(Request() with { ConsumerId = "other-service" }),
            await HashAsync(Request() with { TenantId = ObjectId.GenerateNewId().ToString() }),
        ];
        Assert.Distinct(different);
        // A rotation that leaves the loaded key alone does not restart the consumer.
        Assert.Equal(await HashAsync(Request(version: 2)), await HashAsync(Request(version: 3)));
    }

    [Fact]
    public async Task Names_and_values_cannot_be_shifted_into_each_other()
    {
        var none = new Dictionary<string, ConsumerSecretProjectionKey>();
        var secretToken = Request(plain: []);

        Assert.Distinct(
            (string[])
            [
                await HashAsync(Request(plain: [("AB", "C")]) with { SecretKeys = none }),
                await HashAsync(Request(plain: [("A", "BC")]) with { SecretKeys = none }),
                await HashAsync(Request(plain: [("A", "B"), ("C", "D")]) with { SecretKeys = none }),
                await HashAsync(Request(plain: [("A", "BCD")]) with { SecretKeys = none }),
                await HashAsync(Request(plain: [("TOKEN", "first")]) with { SecretKeys = none }),
                await HashAsync(secretToken),
            ]);
        Assert.Equal(
            await HashAsync(Request(plain: [("A", "1"), ("B", "2")])),
            await HashAsync(Request(plain: [("B", "2"), ("A", "1")])));
    }

    [Fact]
    public async Task Concurrent_first_uses_share_one_key_that_is_stored_encrypted()
    {
        var hashes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => HashAsync(Request())));

        Assert.Single(hashes.Distinct());
        var stored = Assert.Single(await Keys.Find(key => key.TenantId == Data.TenantId).ToListAsync());
        Assert.Equal(Data.TenantId, stored.Id);
        Assert.Equal(32, stored.Key.Ciphertext.Length);
        Assert.Equal($"ConfigurationHashKey({Data.TenantId})", stored.ToString());
    }

    [Fact]
    public async Task New_encryption_key_and_rewrapping_keep_the_hash()
    {
        var original = await HashAsync(Request(), _encryption.OldService);

        Assert.Equal(original, await HashAsync(Request(), _encryption.RotatingService));
        var stored = await Keys.Find(key => key.Id == Data.TenantId).SingleAsync();
        var rewrapped = await _encryption.RotatingService.RewrapAsync(stored.Key, Context(Data.TenantId));
        await Keys.ReplaceOneAsync(
            key => key.Id == stored.Id,
            stored with { Key = Assert.IsType<EncryptedValue>(rewrapped.Value) });

        Assert.Equal(original, await HashAsync(Request(), _encryption.NewOnlyService));
    }

    [Fact]
    public async Task Key_of_another_tenant_or_a_missing_encryption_key_gives_no_hash()
    {
        await HashAsync(Request());
        var stored = await Keys.Find(key => key.Id == Data.TenantId).SingleAsync();
        var other = ObjectId.GenerateNewId().ToString();
        await Keys.InsertOneAsync(stored with { Id = other, TenantId = other });

        await AssertUnavailableAsync(Request() with { TenantId = other }, _encryption.OldService);
        await AssertUnavailableAsync(Request(), _encryption.NewOnlyService);
        Assert.Equal(2, await Keys.CountDocumentsAsync(key => key.Id == Data.TenantId || key.Id == other));
    }

    [Fact]
    public async Task Missing_version_or_key_gives_no_hash()
    {
        await AssertUnavailableAsync(Request(version: 9), _encryption.OldService);
        _versions[1].Remove("token");
        await AssertUnavailableAsync(Request(), _encryption.OldService);
    }

    public override async Task DisposeAsync()
    {
        _encryption.Dispose();
        await base.DisposeAsync();
    }

    private async Task AssertUnavailableAsync(
        ConsumerConfigurationHashRequest request,
        IEnvelopeEncryptionService encryption) =>
        Assert.IsType<ConsumerConfigurationHashUnavailable>(
            (await ComputeAsync(request, encryption)).Value);

    private async Task<string> HashAsync(
        ConsumerConfigurationHashRequest request,
        IEnvelopeEncryptionService? encryption = null) => Assert.IsType<ConsumerConfigurationHash>(
            (await ComputeAsync(request, encryption ?? _encryption.OldService)).Value)
        .Value;

    /// <summary>The Secret version is encrypted with the active key, so only the hash key depends on the past.</summary>
    private async Task<ComputeConsumerConfigurationHashOutcome> ComputeAsync(
        ConsumerConfigurationHashRequest request,
        IEnvelopeEncryptionService encryption)
    {
        LoadSecretVersion load = async (tenantId, secretId, version, ct) =>
            _versions.TryGetValue(version, out var values)
                ? new SecretVersion(
                    $"{secretId}:{version}",
                    tenantId,
                    secretId,
                    version,
                    Assert.IsType<EncryptedValue>(
                        (await encryption.EncryptAsync(
                            JsonSerializer.SerializeToUtf8Bytes(values),
                            EnvelopeEncryptionContext.ForTenant(tenantId, "Secret", secretId, "values", version),
                            ct)).Value),
                    DateTime.UtcNow)
                : null;
        await using var provider = new ServiceCollection()
            .AddSecretsFeature()
            .AddSingleton(Keys)
            .AddSingleton(load)
            .AddSingleton(encryption)
            .AddSingleton(TimeProvider.System)
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ComputeConsumerConfigurationHash>()(request, default);
    }

    private static EnvelopeEncryptionContext Context(string tenantId) =>
        EnvelopeEncryptionContext.ForTenant(tenantId, "ConfigurationHashKey", tenantId, "key", 1);

    private ConsumerConfigurationHashRequest Request(
        long version = 1,
        string secretName = "TOKEN",
        (string Name, string Value)[]? plain = null) => new(
        Data.TenantId,
        Consumer,
        "service",
        (plain ?? [("MODE", "test")]).ToDictionary(pair => pair.Name, pair => pair.Value),
        new Dictionary<string, ConsumerSecretProjectionKey>
        {
            [secretName] = new(SecretId, "token", "native", "token", version),
        });
}
