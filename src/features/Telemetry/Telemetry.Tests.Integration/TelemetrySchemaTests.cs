// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Telemetry.Domain;
using Pole.Testing;
using Xunit;

namespace Pole.Features.Telemetry.Tests.Integration;

[Collection(TelemetryMongoCollection.Collection)]
public sealed class TelemetrySchemaTests(
    MongoReplicaSetFixture mongo
) : IAsyncLifetime
{
    private readonly TelemetryTestSetup setup = new(mongo);

    private IMongoCollection<BsonDocument> Documents =>
        mongo.Database.GetCollection<BsonDocument>("TelemetryDestinations");

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Every_settings_variant_is_accepted_and_incomplete_or_unknown_shapes_are_rejected()
    {
        await using var host = await setup.StartAsync();
        var key = TelemetrySecretKey.Create(Id(), "token");
        await setup.Destinations.InsertManyAsync(
        [
            Destination(
                "system",
                "https://otlp.example",
                new SystemTrustTls(),
                new TelemetryHeader("authorization", key)),
            Destination("custom", "https://otlp.example", new CustomCaTls(key)),
            Destination("insecure", "http://otlp.example", new InsecureTls()),
        ]);

        Action<BsonDocument>[] changes =
        [
            document => document.Remove("TenantId"),
            document => document.Remove("ResourceGroupId"),
            document => document.Remove("IsolationScopeId"),
            document => document.Remove("ReferenceFence"),
            document => document["Unknown"] = 1,
            document => document["Revision"] = 0L,
            document => document["ResourceGroupId"] = "text",
            document => document["Settings"]["Protocol"] = "Unknown",
            document => document["Settings"]["Token"] = "value",
            document => document["Settings"]["Headers"][0]["Value"] = "value",
            document => document["Settings"]["Tls"]["_t"] = new BsonArray { "TelemetryTls", "CustomCaTls" },
        ];
        foreach (var change in changes)
        {
            var invalid = Destination(
                    "invalid",
                    "https://otlp.example",
                    new SystemTrustTls(),
                    new TelemetryHeader("authorization", key))
                .ToBsonDocument();
            change(invalid);
            var error = await Assert.ThrowsAsync<MongoWriteException>(() => Documents.InsertOneAsync(invalid));
            Assert.Equal(121, error.WriteError.Code);
        }

        using var metadata = await mongo.Database.ListCollectionsAsync(
            new ListCollectionsOptions { Filter = new BsonDocument("name", "TelemetryDestinations") });
        var options = (await metadata.ToListAsync()).Single()["options"].AsBsonDocument;
        Assert.Equal("strict", options["validationLevel"].AsString);
        Assert.Equal("error", options["validationAction"].AsString);
    }

    [Fact]
    public async Task A_name_is_unique_within_its_tenant_only()
    {
        await using var host = await setup.StartAsync();
        var first = Destination("traces", "https://otlp.example", new SystemTrustTls());
        await setup.Destinations.InsertOneAsync(first);
        await setup.Destinations.InsertOneAsync(first with { Id = Id(), TenantId = Id() });

        var error = await Assert.ThrowsAsync<MongoWriteException>(() =>
            setup.Destinations.InsertOneAsync(first with { Id = Id(), ResourceGroupId = Id() }));
        Assert.Equal(ServerErrorCategory.DuplicateKey, error.WriteError.Category);
        Assert.Contains("UX_TelemetryDestinations_Tenant_Name", error.Message);
    }

    [Fact]
    public async Task Bindings_and_defaults_are_strict_and_unique_per_resource_and_group()
    {
        await using var host = await setup.StartAsync();
        var delivery = DestinationDelivery.Create(Id(), new TelemetrySignals(true, true, false));
        var resource = new TelemetryBindingFactory.Resource(
            TestPlatformDefaults.TenantId,
            Id(),
            TestTelemetryService.Bindable,
            Id());
        var bindings = mongo.Database.GetCollection<TelemetryBinding>("TelemetryBindings");
        var binding = TelemetryBindingFactory.Create(resource, delivery, null, Options());
        await bindings.InsertManyAsync(
        [
            binding,
            TelemetryBindingFactory.Create(
                resource with { ResourceId = Id() },
                new OptedOutDelivery(),
                "opted-out",
                Options()),
        ]);
        var secondBinding = await Assert.ThrowsAsync<MongoWriteException>(() =>
            bindings.InsertOneAsync(binding with { Id = Id() }));
        Assert.Contains("UX_TelemetryBindings_Tenant_Resource", secondBinding.Message);
        var secondName = await Assert.ThrowsAsync<MongoWriteException>(() => bindings.InsertOneAsync(
            binding with { Id = Id(), ResourceId = Id(), DeclarationName = "opted-out" }));
        Assert.Contains("UX_TelemetryBindings_Tenant_DeclarationName", secondName.Message);
        await AssertRejectedAsync(
            "TelemetryBindings",
            () => (binding with { Id = Id(), ResourceId = Id() }).ToBsonDocument());

        var defaults = mongo.Database.GetCollection<TelemetryGroupDefault>("TelemetryGroupDefaults");
        var groupDefault = TelemetryBindingFactory.CreateGroupDefault(
            TestPlatformDefaults.TenantId,
            resource.ResourceGroupId,
            delivery,
            Options());
        await defaults.InsertOneAsync(groupDefault);
        var secondDefault = await Assert.ThrowsAsync<MongoWriteException>(() =>
            defaults.InsertOneAsync(groupDefault with { Id = Id() }));
        Assert.Contains("UX_TelemetryGroupDefaults_Tenant_Group", secondDefault.Message);
        await AssertRejectedAsync(
            "TelemetryGroupDefaults",
            () => (groupDefault with { Id = Id(), ResourceGroupId = Id() }).ToBsonDocument());
    }

    private async Task AssertRejectedAsync(string collection, Func<BsonDocument> valid)
    {
        Action<BsonDocument>[] changes =
        [
            document => document.Remove("TenantId"),
            document => document.Remove("ResourceGroupId"),
            document => document.Remove("Delivery"),
            document => document["Unknown"] = 1,
            document => document["Revision"] = 0L,
            document => document["Delivery"]["Signals"].AsBsonDocument.Remove("Logs"),
            document => document["Delivery"]["DestinationId"] = "text",
            document => document["Delivery"]["Unknown"] = 1,
        ];
        foreach (var change in changes)
        {
            var invalid = valid();
            change(invalid);
            var error = await Assert.ThrowsAsync<MongoWriteException>(() =>
                mongo.Database.GetCollection<BsonDocument>(collection).InsertOneAsync(invalid));
            Assert.Equal(121, error.WriteError.Code);
        }
    }

    private static TelemetryBindingFactory.CreateOptions Options() => new(Id(), DateTime.UtcNow);

    private static string Id() => ObjectId.GenerateNewId().ToString();

    private static TelemetryDestination Destination(
        string name,
        string endpoint,
        TelemetryTls tls,
        params TelemetryHeader[] headers) => TelemetryDestinationFactory.Create(
        new TelemetryDestinationFactory.Placement(TestPlatformDefaults.TenantId, Id(), Id()),
        name,
        ExternalTelemetrySettings.Create(endpoint, OtlpProtocol.Grpc, headers, tls),
        new TelemetryDestinationFactory.CreateOptions(Id(), DateTime.UtcNow));
}
