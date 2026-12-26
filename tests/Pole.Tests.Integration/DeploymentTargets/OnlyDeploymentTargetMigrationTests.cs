// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Application.Mongo;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.DeploymentTargets.Migrations;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.DeploymentTargets;

[Collection(IntegrationTestCollection.Global)]
public sealed class OnlyDeploymentTargetMigrationTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private IMongoCollection<DeploymentTarget> Targets => Fixture.DbContext.DeploymentTargets;

    [Fact]
    public async Task ASecondTarget_IsRefusedByTheDatabase()
    {
        await new OnlyDeploymentTargetMigration().Up(Fixture.Database);
        await Targets.InsertOneAsync(DeploymentTargetNetworkPolicyTests.Target());

        var exception = await Assert.ThrowsAsync<MongoWriteException>(() =>
            Targets.InsertOneAsync(DeploymentTargetNetworkPolicyTests.Target()));

        Assert.Equal(ServerErrorCategory.DuplicateKey, exception.WriteError.Category);
        Assert.Contains(DeploymentTargetIndexes.OnlyTarget, exception.WriteError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInstallationWithTwoTargets_DoesNotStart_AndLearnsWhy()
    {
        await Targets.InsertManyAsync(
            [DeploymentTargetNetworkPolicyTests.Target(), DeploymentTargetNetworkPolicyTests.Target()]);

        var exception
            = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new OnlyDeploymentTargetMigration().Up(Fixture.Database));

        Assert.Contains("has 2 deployment targets", exception.Message, StringComparison.Ordinal);
        Assert.Contains("exactly one cluster", exception.Message, StringComparison.Ordinal);
        Assert.Equal(2, await Targets.CountDocumentsAsync(FilterDefinition<DeploymentTarget>.Empty));
    }
}
