using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.StorageProfiles.Application.Observation;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.StorageProfiles.Domain.Observation;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.StorageProfiles;

[Collection(IntegrationTestCollection.Global3)]
public sealed class ObservationExpiryStorageProfileTests(
    MongoReplicaSetFixture fixture
)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Representative_DemandAndLeaseUseServerClockWithoutExtendingOriginalBound(bool embedded) =>
        StorageProfileTestStore.RunAsync(
            fixture,
            embedded,
            async (database, services) =>
            {
                var store = services.GetRequiredService<IStorageObservationStore>();
                var demands = services.GetRequiredService<IMongoCollection<StorageObservationDemandDocument>>();
                var targetId = ObjectId.GenerateNewId().ToString();
                await database.DbContext.DeploymentTargets.InsertOneAsync(TestData.SeedDeploymentTarget(targetId));
                var context = new StorageObservationContext(targetId, 1);
                var identity = new StorageObservationDemandIdentity(targetId, "interest", "connection", "session");
                var demand = new StorageObservationDemand(identity, DateTimeOffset.MaxValue);
                var all = FilterDefinition<StorageObservationDemandDocument>.Empty;

                var before = await ServerNowAsync(database.Database);
                Assert.IsType<StorageObservationMutationAccepted>((await store.PutDemandAsync(demand, context)).Value);
                var written = await demands.Find(all).SingleAsync();
                var after = await ServerNowAsync(database.Database);
                Assert.InRange(written.ExpiresAtUtc, before.AddSeconds(60), after.AddSeconds(60));

                var bound = after.AddSeconds(30);
                Assert.IsType<StorageObservationMutationAccepted>(
                    (await store.RenewDemandAsync(demand with { ExpiresAtUtc = bound }, context)).Value);
                Assert.IsType<StorageObservationMutationAccepted>(
                    (await store.RenewDemandAsync(demand, context)).Value);
                written = await demands.Find(all).SingleAsync();
                Assert.Equal(bound, written.OriginalExpiresAtUtc);
                Assert.Equal(bound, written.ExpiresAtUtc);

                var expired = new StorageObservationDemand(
                    identity with { SubscriptionId = "past" },
                    DateTimeOffset.UnixEpoch);
                var rejected
                    = Assert.IsType<StorageObservationRejected>((await store.PutDemandAsync(expired, context)).Value);
                Assert.Equal(StorageObservationRejection.NoDemand, rejected.Reason);
                Assert.Equal(1, await demands.CountDocumentsAsync(all));

                before = await ServerNowAsync(database.Database);
                var owner = Assert.IsType<StorageObservationOwnership>(
                    (await store.ClaimLeaseAsync(context, "replica-a")).Value);
                var control = await store.LoadControlAsync(owner.Lease.DeploymentTargetId);
                after = await ServerNowAsync(database.Database);
                Assert.InRange(control!.LeaseExpiresAtUtc!.Value, before.AddSeconds(30), after.AddSeconds(30));
            });

    private static async Task<DateTime> ServerNowAsync(IMongoDatabase database) =>
        (await database.RunCommandAsync<BsonDocument>(new BsonDocument("serverStatus", 1)))["localTime"]
        .ToUniversalTime();
}
