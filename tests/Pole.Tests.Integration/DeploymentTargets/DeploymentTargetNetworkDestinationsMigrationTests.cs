// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.DeploymentTargets.Migrations;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.DeploymentTargets;

[Collection(IntegrationTestCollection.Global)]
public sealed class DeploymentTargetNetworkDestinationsMigrationTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    [Fact]
    public async Task TargetStoredBeforeDestinations_IsReadableAndConfigurableAfterTheMigration()
    {
        const string field = "WorkloadConfiguration.NetworkDestinations";
        var target = DeploymentTargetNetworkPolicyTests.Target();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        var stored = Fixture.Database.GetCollection<BsonDocument>("DeploymentTargets");
        var removed = await stored.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Exists(field),
            Builders<BsonDocument>.Update.Unset(field));
        Assert.Equal(1, removed.ModifiedCount);

        await new DeploymentTargetNetworkDestinationsMigration().Up(Fixture.Database);

        var configuration = (await LoadAsync(target.Id)).WorkloadConfiguration;
        Assert.Empty(configuration.NetworkDestinations.Entries);
        var destinations = new DeploymentTargetNetworkDestinations(
            configuration.NetworkDestinations.Entries.Add(
                "kubernetes-api",
                new DeploymentTargetCidrNetworkDestination(["192.0.2.10/32"], [6443])));
        await Fixture.DbContext.DeploymentTargets.ReplaceOneAsync(
            item => item.Id == target.Id,
            target with
            {
                WorkloadConfiguration = configuration.Reconfigure(
                    configuration.Ingress,
                    configuration.NetworkSources,
                    destinations),
            });

        await new DeploymentTargetNetworkDestinationsMigration().Up(Fixture.Database);
        Assert.True(
            (await LoadAsync(target.Id)).WorkloadConfiguration.NetworkDestinations.EquivalentTo(destinations));
    }

    private Task<DeploymentTarget> LoadAsync(string id) =>
        Fixture.DbContext.DeploymentTargets.Find(item => item.Id == id).SingleAsync();
}
