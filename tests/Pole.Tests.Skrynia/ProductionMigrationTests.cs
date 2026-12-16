using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Migrations;
using Pole.Platform.Hosting;
using Pole.Server.Extensions;
using Xunit;
using Xunit.Abstractions;

namespace Pole.Tests.Skrynia;

public sealed class ProductionMigrationTests(
    ITestOutputHelper output
)
{
    [Fact]
    public async Task Complete_production_catalog_keeps_exact_ledger_types_and_timestamps_on_repeat_and_reopen()
    {
        using var file = new SkryniaDatabase();
        var migrations = file.Services.GetServices<IMigration>().ToArray();
        AssertCatalog(migrations);
        output.WriteLine(
            $"Production migrations: {migrations.Length} ({migrations.Count(migration => migration is not FeatureScopedMigration)} ObjectId; {migrations.OfType<FeatureScopedMigration>().Count()} scoped string IDs)");
        output.WriteLine("SQLite artifacts: " + file.DirectoryPath);
        await RunMigrations(file.Services, migrations);
        var baseline = await Ledger(file.Database);
        Assert.Equal(migrations.Length, baseline.Count);
        foreach (var migration in migrations)
        {
            var id = DurableId(migration);
            var row = Assert.Single(baseline, document => document["_id"].Equals(id));
            Assert.Equal(
                migration is FeatureScopedMigration ? BsonType.String : BsonType.ObjectId,
                row["_id"].BsonType);
            Assert.Equal(migration.Name, row["Name"].AsString);
            Assert.Equal(migration.Description, row["Description"].AsString);
            Assert.Equal(BsonType.DateTime, row["AppliedOnUtc"].BsonType);
        }

        output.WriteLine(string.Join(Environment.NewLine, baseline.Select(row => row.ToJson())));
        await RunMigrations(file.Services, migrations);
        Assert.Equal(baseline, await Ledger(file.Database));
        file.Reopen();
        var reopened = file.Services.GetServices<IMigration>().ToArray();
        AssertCatalog(reopened);
        await RunMigrations(file.Services, reopened);
        Assert.Equal(baseline, await Ledger(file.Database));
        Assert.Equal(
            0,
            await file.Database
                .GetCollection<BsonDocument>("__migration_locks")
                .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    internal static async Task<List<BsonDocument>> Ledger(IMongoDatabase database) =>
        (await database.GetCollection<BsonDocument>("__migrations")
            .Find(FilterDefinition<BsonDocument>.Empty)
            .ToListAsync()).OrderBy(row => row["_id"].BsonType)
        .ThenBy(row => row["_id"].ToString(), StringComparer.Ordinal)
        .ToList();

    private static async Task RunMigrations(IServiceProvider services, IReadOnlyList<IMigration> migrations)
    {
        try
        {
            await services.GetRequiredService<MigrationRunner>().RunMigrations();
        }
        catch (Exception error)
        {
            var applied = await Ledger(services.GetRequiredService<IMongoDatabase>());
            var pending = migrations.Where(m => applied.All(row => !row["_id"].Equals(DurableId(m))));
            throw new InvalidOperationException(
                "Production migration failure. Remaining catalog: " + string.Join(
                    ", ",
                    pending.Select(m => $"{DurableId(m)} {m.GetType().FullName}")),
                error);
        }
    }

    internal static BsonValue DurableId(IMigration migration) => migration is FeatureScopedMigration scoped
        ? new BsonString(scoped.DurableId)
        : new BsonObjectId(migration.Id);

    private static void AssertCatalog(IMigration[] migrations)
    {
        Assert.NotEmpty(migrations);
        Assert.Equal(migrations.Length, migrations.Select(DurableId).Distinct().Count());
        Assert.Equal(
            new[]
            {
                "pole.postgres/6a700003b213917a38c38001", "pole.redis/6a700001b213917a38c38001",
                "pole.redis/6a700002b213917a38c38001"
            },
            migrations.OfType<FeatureScopedMigration>().Select(m => m.DurableId).Order(StringComparer.Ordinal));
        var expected = PolePlatform.MigrationAssemblies
            .Concat(ServiceMigrations.ApplicationMigrationAssemblies)
            .Distinct()
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IMigration).IsAssignableFrom(type));
        Assert.Equal(
            expected.OrderBy(type => type.FullName, StringComparer.Ordinal),
            migrations.Where(m => m is not FeatureScopedMigration)
                .Select(m => m.GetType())
                .OrderBy(type => type.FullName, StringComparer.Ordinal));
    }
}
