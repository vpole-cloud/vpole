// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceConnections.Application.Commands;
using Pole.Features.ResourceConnections.Application.Declarations;
using Pole.Features.ResourceConnections.Application.Topology;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.ResourceConnections.Tests;

/// <summary>Every entry point accepts and rejects the same names.</summary>
public sealed class ResourceConnectionNameRuleTests
{
    private const string ValidId = "507f1f77bcf86cd799439011";

    public static TheoryData<string, bool> Names =>
        new()
        {
            { "a", true },
            { "orders-cache", true },
            { "orders--cache-2", true },
            { new string('a', ResourceConnectionName.MaximumLength), true },
            { "", false },
            { "-", false },
            { "1orders", false },
            { "-orders", false },
            { "orders-", false },
            { "Orders", false },
            { "orders_1", false },
            { "orders.1", false },
            { "orders 1", false },
            { "\u043erders", false }, // A Cyrillic letter that looks like "o".
            { new string('a', ResourceConnectionName.MaximumLength + 1), false },
        };

    [Theory]
    [MemberData(nameof(Names))]
    public void Domain_follows_the_name_rule(string name, bool valid)
    {
        var failure = Record.Exception(() => ResourceConnectionFactory.Create(
            ValidId,
            "tenant",
            name,
            ResourceTypeId.Create("pole/web-service"),
            "source",
            "source-group",
            ResourceTypeId.Create("pole/redis"),
            "destination",
            "destination-group",
            "redis",
            ConnectionTargetSnapshot.Create(
                "target",
                "deployment",
                "cell",
                "namespace",
                "service",
                6379,
                6379,
                new ConnectionSourcePlacement("source-deployment", "cell", "namespace"))));

        if (valid)
            Assert.Null(failure);
        else
            Assert.IsType<ArgumentException>(failure);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void The_command_follows_the_name_rule(string name, bool valid)
    {
        var result = new CreateResourceConnectionValidator().Validate(
            new CreateResourceConnection(
                "tenant",
                name,
                new ResourceReference("WebService", "orders"),
                new ResourceReference("RedisService", "cache"),
                "redis"));

        if (valid)
            Assert.True(result.IsValid);
        else
            Assert.Equal("Name", Assert.Single(result.Errors).PropertyName);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Declarations_follow_the_name_rule(string name, bool valid)
    {
        var type = ResourceTypeId.Create("pole/web-service");
        var locators = new ResourceGroupLocators(
        [
            new ResourceGroupLocatorRegistration(
                typeof(ResourceConnection),
                new ResourceNotFoundProblem("not-found", "Not found", "id"),
                (
                    _, _,
                    _, _) => Task.FromResult<string?>(null),
                new NamedResourceType(type.Value, "read", "write", "WebService")),
        ]);
        var endpoints = new ResourceConnectionEndpointCatalog(
            [new ResourceConnectionSourceCapability(type)],
            [new Destination(type)]);
        // The compiler asks a provider for its schema and name length only, never for stored data.
        var compiler = new ManifestCompiler(
            new DeclarativeProviderRegistry(
            [
                new DeclarativeResourceConnectionProvider(
                    null!,
                    locators,
                    endpoints,
                    null!,
                    null!,
                    null!,
                    null!,
                    null!,
                    null!,
                    null!),
            ]));

        var snapshot = compiler.Compile(
        [
            new ManifestFile(
                "connection.yaml",
                $$"""
                  apiVersion: {{ManifestCompiler.ApiVersion}}
                  kind: ResourceConnection
                  metadata:
                    name: "{{name}}"
                  spec:
                    source:
                      kind: WebService
                      name: orders
                    destination:
                      kind: WebService
                      name: billing
                    endpoint: http
                  """),
        ]);

        if (valid)
            Assert.Equal(name, Assert.Single(snapshot.Declarations).Address.Name);
        else
            Assert.Equal("metadata.name", Assert.Single(snapshot.Diagnostics).Field);
    }

    private sealed class Destination(
        ResourceTypeId type
    ) : IResourceConnectionDestinationCapability
    {
        public ResourceTypeId ResourceType => type;

        public Task<LoadResourceConnectionEndpointsOutcome> LoadAsync(
            LoadResourceConnectionDestinationRequest request,
            IClientSessionHandle session,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, ResourceConnectionEndpointsFound>> LoadAvailableAsync(
            string tenantId,
            IReadOnlyCollection<string> resourceIds,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
