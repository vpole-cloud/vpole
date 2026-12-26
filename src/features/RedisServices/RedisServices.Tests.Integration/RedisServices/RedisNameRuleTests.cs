// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.RedisServices.Application.Endpoints;
using Pole.Features.RedisServices.Domain;
using Pole.Features.RedisServices.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Features.RedisServices.Tests.Integration.RedisServices;

/// <summary>Every entry point accepts and rejects the same names.</summary>
public sealed class RedisNameRuleTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const int DocumentValidationFailure = 121;

    private static readonly IReadOnlyDictionary<string, bool> Names = new Dictionary<string, bool>
    {
        ["a"] = true,
        ["cache"] = true,
        ["orders-cache-2"] = true,
        ["orders--cache"] = true,
        [new string('a', RedisName.MaximumLength)] = true,
        [""] = false,
        ["-"] = false,
        ["1cache"] = false,
        ["-cache"] = false,
        ["cache-"] = false,
        ["Cache"] = false,
        ["cache_1"] = false,
        ["cache.1"] = false,
        ["cache 1"] = false,
        ["cach\u0435"] = false, // A Cyrillic letter that looks like "e".
        [new string('a', RedisName.MaximumLength + 1)] = false,
    };

    [Fact]
    public void Domain_follows_the_name_rule()
    {
        foreach (var (name, valid) in Names)
        {
            var failure = Record.Exception(() => Create(name));

            if (valid)
                Assert.Null(failure);
            else
                Assert.IsType<ArgumentException>(failure);
        }
    }

    [Fact]
    public async Task Rest_follows_the_name_rule()
    {
        var group = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());

        foreach (var (name, valid) in Names)
        {
            var result = await Mediator.Send(RedisTestData.CreateRedis(group.Name, name));

            if (valid)
                result.AssertSuccess();
            else
                Assert.Equal("Name", Assert.Single(result.AssertValidationRejected().Errors).Key);
        }
    }

    [Fact]
    public void Declarations_follow_the_name_rule()
    {
        var compiler = new ManifestCompiler(
            new DeclarativeProviderRegistry(Services.GetServices<IDeclarativeResourceProvider>()));

        foreach (var (name, valid) in Names)
        {
            var snapshot = compiler.Compile([new ManifestFile("redis.yaml", Manifest(name))]);

            if (valid)
            {
                Assert.Empty(snapshot.Diagnostics);
                Assert.Equal(name, Assert.Single(snapshot.Declarations).Address.Name);
            }
            else
                Assert.Equal("metadata.name", Assert.Single(snapshot.Diagnostics).Field);
        }
    }

    [Fact]
    public async Task Mongo_schema_follows_the_name_rule()
    {
        var documents = Fixture.Database.GetCollection<BsonDocument>("RedisServices");

        foreach (var (name, valid) in Names)
        {
            var document = Create("cache").ToBsonDocument();
            document[nameof(Redis.Name)] = name;

            var failure = await Record.ExceptionAsync(() => documents.InsertOneAsync(document));

            if (valid)
                Assert.Null(failure);
            else
                Assert.Equal(DocumentValidationFailure, Assert.IsType<MongoWriteException>(failure).WriteError.Code);
        }
    }

    private static Redis Create(string name) => RedisFactory.Create(
        RedisTestData.TenantId,
        name,
        ObjectId.GenerateNewId().ToString(),
        new RedisSpec(new Storage(5, RedisTestData.DefaultStorageProfileId)),
        RedisFactory.DefaultCreateOptions);

    private static string Manifest(string name) => $$"""
                                                     apiVersion: {{ManifestCompiler.ApiVersion}}
                                                     kind: RedisService
                                                     metadata:
                                                       name: "{{name}}"
                                                     spec:
                                                       resourceGroup: shop
                                                       placement:
                                                         deploymentTarget: primary
                                                         computeProfile: small
                                                       storage:
                                                         sizeGb: 5
                                                         profile: standard
                                                     """;
}
