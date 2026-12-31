// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

public sealed class IntegrationFixtureContractTests
{
    [Fact]
    public void EveryMongoTestDeclaresItsCollectionAndPhysicalIsolationWhenGlobal()
    {
        var types = typeof(IntegrationFixtureContractTests).Assembly
            .GetTypes()
            .Where(type => type is { IsAbstract: false, IsClass: true } && type.GetConstructors()
                .Any(ctor =>
                    ctor.GetParameters().Any(parameter => parameter.ParameterType == typeof(MongoReplicaSetFixture))));
        Assert.NotEmpty(types);
        foreach (var type in types)
        {
            var collection = type.CustomAttributes.SingleOrDefault(attribute =>
                attribute.AttributeType == typeof(CollectionAttribute));
            var name = collection is null ? null : (string)Assert.Single(collection.ConstructorArguments).Value!;
            if (typeof(IIsolatedIntegrationTest).IsAssignableFrom(type))
                Assert.True(
                    name is null or IntegrationTestCollection.Exclusive or IntegrationTestCollection.HangfireLogging,
                    $"{type.FullName} has its own database, so it must not wait in the collection {name}.");
            else
                Assert.True(
                    IntegrationTestCollection.IsTenant(name),
                    $"{type.FullName} shares a database, so it needs a tenant collection.");
        }
    }
}
