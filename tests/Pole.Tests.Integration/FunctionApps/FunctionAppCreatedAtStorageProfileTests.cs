using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

[Collection(IntegrationTestCollection.Global4)]
public sealed class FunctionAppCreatedAtStorageProfileTests(
    MongoReplicaSetFixture fixture
)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Prepared_apps_round_trip_in_creation_order_within_their_tenant(bool embedded) =>
        StorageProfileTestStore.RunAsync(
            fixture,
            embedded,
            async (_, services) =>
            {
                var apps = services.GetRequiredService<IMongoCollection<FunctionApp>>();
                var indexes = await (await apps.Indexes.ListAsync()).ToListAsync();
                var index = Assert.Single(indexes, item => item["name"] == "IX_FunctionApps_Tenant_CreatedAt");
                Assert.Equal(new BsonDocument { { "TenantId", 1 }, { "CreatedAtUtc", -1 } }, index["key"]);

                var tenant = ObjectId.GenerateNewId().ToString();
                var otherTenant = ObjectId.GenerateNewId().ToString();
                var instant = new DateTimeOffset(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);
                var first = Prepared(tenant, "first", instant.AddMilliseconds(-1));
                var lower = Prepared(tenant, "lower", instant.AddTicks(1));
                var upper = Prepared(tenant, "upper", instant.AddTicks(2));
                var last = Prepared(tenant, "last", instant.AddMilliseconds(1));
                var foreign = Prepared(otherTenant, "foreign", lower.CreatedAtUtc);
                await apps.InsertManyAsync([upper, foreign, first, last, lower]);

                var list = services.GetRequiredService<LoadFunctionAppPage>();
                var page = await list(new FunctionAppListQuery(tenant, null, null, 1, 10));
                Assert.Equal(4L, page.TotalCount);
                Assert.Equal([last.Id, upper.Id, lower.Id, first.Id], page.Items.Select(app => app.Id));
                var filters = Builders<FunctionApp>.Filter;
                var range = filters.Eq(app => app.TenantId, tenant) &
                    filters.Gte(app => app.CreatedAtUtc, lower.CreatedAtUtc) & filters.Lt(
                        app => app.CreatedAtUtc,
                        last.CreatedAtUtc);
                var matches = await apps.Find(range).SortBy(app => app.CreatedAtUtc).ToListAsync();
                Assert.Equal([lower.Id, upper.Id], matches.Select(app => app.Id));
                Assert.Equal([lower.CreatedAtUtc, upper.CreatedAtUtc], matches.Select(app => app.CreatedAtUtc));
            });

    private static FunctionApp Prepared(
        string tenantId,
        string name,
        DateTimeOffset createdAtUtc) => FunctionAppFactory.CreatePrepared(
        tenantId,
        ObjectId.GenerateNewId().ToString(),
        new FunctionPlacementIdentity(
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString()),
        name,
        name,
        createdAtUtc,
        FunctionAppFactory.DefaultCreateOptions);
}
