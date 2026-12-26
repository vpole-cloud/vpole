// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Compiler;
using Pole.Features.SeaweedFS.Application.Declarations;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Integration;

/// <summary>Every entry point accepts and rejects the same names.</summary>
[Collection(SeaweedFSCollection.Name)]
public sealed class SeaweedFSNameRuleTests(
    SeaweedFSHostFixture fixture
) : SeaweedFSHostTestBase(fixture)
{
    private const int DocumentValidationFailure = 121;

    private static readonly IReadOnlyDictionary<string, bool> Names = new Dictionary<string, bool>
    {
        ["a"] = true,
        ["media"] = true,
        ["media-files-2"] = true,
        ["media--files"] = true,
        [new string('a', SeaweedFSName.MaximumLength)] = true,
        [""] = false,
        ["-"] = false,
        ["1media"] = false,
        ["-media"] = false,
        ["media-"] = false,
        ["Media"] = false,
        ["media_1"] = false,
        ["media.1"] = false,
        ["media 1"] = false,
        ["m\u0435dia"] = false, // A Cyrillic letter that looks like "e".
        [new string('a', SeaweedFSName.MaximumLength + 1)] = false,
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
    public void Rest_follows_the_name_rule()
    {
        var validator = new CreateSeaweedFSValidator();

        foreach (var (name, valid) in Names)
        {
            var result = validator.Validate(
                new CreateSeaweedFSServiceRequest(Case.CreateBody(name), Case.TenantId).ToCommand());

            if (valid)
                Assert.True(result.IsValid);
            else
                Assert.Equal("Name", Assert.Single(result.Errors).PropertyName);
        }
    }

    [Fact]
    public void Declarations_follow_the_name_rule()
    {
        // The compiler asks a provider for its schema and name length only, never for stored data.
        var compiler = new ManifestCompiler(
            new DeclarativeProviderRegistry(
                [new DeclarativeSeaweedFSProvider(null!, null!, null!, null!, null!, null!)]));

        foreach (var (name, valid) in Names)
        {
            var snapshot = compiler.Compile([new ManifestFile("seaweedfs.yaml", Manifest(name))]);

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
        var documents = Case.Collection<BsonDocument>("SeaweedFS");

        foreach (var (name, valid) in Names)
        {
            var document = Create("media").ToBsonDocument();
            document[nameof(SeaweedFSService.Name)] = name;

            var failure = await Record.ExceptionAsync(() => documents.InsertOneAsync(document));

            if (valid)
                Assert.Null(failure);
            else
                Assert.Equal(DocumentValidationFailure, Assert.IsType<MongoWriteException>(failure).WriteError.Code);
        }
    }

    private SeaweedFSService Create(string name) => SeaweedFSFactory.Create(
        Case.TenantId,
        name,
        Case.Group.Id,
        new SeaweedFSSpec(
            SeaweedFSMode.SingleNode,
            new SeaweedFSStorage(10, ObjectId.GenerateNewId().ToString()),
            new EmbeddedSeaweedFSMetadata()),
        ImmutableHashSet<string>.Empty,
        ObjectId.GenerateNewId().ToString(),
        new SeaweedFSQuotaCharge(100, 128, 4, 12));

    private static string Manifest(string name) => $$"""
                                                     apiVersion: {{ManifestCompiler.ApiVersion}}
                                                     kind: {{DeclarativeSeaweedFSProvider.ResourceKind}}
                                                     metadata:
                                                       name: "{{name}}"
                                                     spec:
                                                       resourceGroup: shop
                                                       mode: SingleNode
                                                       placement:
                                                         deploymentTarget: primary
                                                         computeProfile: small
                                                       storage:
                                                         sizeGb: 5
                                                         profile: standard
                                                     """;
}
