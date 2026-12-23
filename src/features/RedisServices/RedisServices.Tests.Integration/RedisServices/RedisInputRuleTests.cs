// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Endpoints;
using Pole.Features.RedisServices.Domain;
using Pole.Features.RedisServices.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Features.RedisServices.Tests.Integration.RedisServices;

/// <summary>REST and declarations accept and reject the same storage sizes and tags.</summary>
public sealed class RedisInputRuleTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    [Theory]
    [InlineData(RedisStorageSize.MinimumGb, true)]
    [InlineData(RedisStorageSize.MaximumGb, true)]
    [InlineData(RedisStorageSize.MinimumGb - 1, false)]
    [InlineData(RedisStorageSize.MaximumGb + 1, false)]
    public void Storage_size(int sizeGb, bool valid)
    {
        Assert.Equal(valid ? [] : ["Storage.SizeGb"], CreationErrors(sizeGb, []));
        Assert.Equal(valid ? [] : ["Body.Spec.Storage.SizeGb"], UpdateErrors(sizeGb, []));
        Assert.Equal(valid ? [] : ["spec.storage.sizeGb"], DeclarationErrors(sizeGb, []));
    }

    [Theory]
    [InlineData("orders", true)]
    [InlineData("team a", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("\t", false)]
    public void Tag(string tag, bool valid)
    {
        string[] tags = ["cache", tag];

        Assert.Equal(valid ? [] : ["Tags"], CreationErrors(5, tags));
        Assert.Equal(valid ? [] : ["Body.Tags"], UpdateErrors(5, tags));
        Assert.Equal(valid ? [] : ["spec.tags"], DeclarationErrors(5, tags));
    }

    private static string[] CreationErrors(int sizeGb, string[] tags) =>
    [
        .. new CreateRedisValidator().Validate(
                RedisTestData.CreateRedis("shop") with
                {
                    Storage = new RedisStorageSpec(sizeGb, "standard"),
                    Tags = [.. tags],
                })
            .Errors.Select(error => error.PropertyName),
    ];

    private static string[] UpdateErrors(int sizeGb, string[] tags) =>
    [
        .. new UpdateRedisServiceValidator().Validate(
                new UpdateRedisServiceRequest(
                    ObjectId.GenerateNewId().ToString(),
                    new UpdateRedisServiceRequestBody(
                        new RedisSpecDto(new StorageDto(sizeGb, RedisTestData.DefaultStorageProfileId)),
                        [.. tags]),
                    RedisTestData.TenantId,
                    RedisTestData.User))
            .Errors.Select(error => error.PropertyName),
    ];

    private string?[] DeclarationErrors(int sizeGb, string[] tags) =>
    [
        .. new ManifestCompiler(
                new DeclarativeProviderRegistry(Services.GetServices<IDeclarativeResourceProvider>()))
            .Compile([new ManifestFile("redis.yaml", Manifest(sizeGb, tags))])
            .Diagnostics.Select(diagnostic => diagnostic.Field),
    ];

    private static string Manifest(int sizeGb, string[] tags) => $$"""
        apiVersion: {{ManifestCompiler.ApiVersion}}
        kind: RedisService
        metadata:
          name: cache
        spec:
          resourceGroup: shop
          placement:
            deploymentTarget: primary
            computeProfile: small
          storage:
            sizeGb: {{sizeGb}}
            profile: standard
          tags: {{JsonSerializer.Serialize(tags)}}
        """;
}
