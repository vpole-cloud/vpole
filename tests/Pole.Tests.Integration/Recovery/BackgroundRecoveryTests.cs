using System.Globalization;
using Hangfire;
using Hangfire.Common;
using Hangfire.Mongo;
using Hangfire.Mongo.Migration.Strategies;
using Hangfire.Mongo.Migration.Strategies.Backup;
using Hangfire.Mongo.UtcDateTime;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.SourceBuilds.Application.Jobs;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Recovery;

public abstract class BackgroundRecoveryTests(
    MongoReplicaSetFixture fixture
)
{
    protected static readonly string TenantA = Id(1);
    protected static readonly string TenantB = Id(2);
    protected static string Id(int value) => value.ToString("x24", CultureInfo.InvariantCulture);

    protected Task RunAsync(
        bool embedded,
        Func<TestDatabaseScope, IServiceProvider, Task> run,
        Action<IServiceCollection>? configure = null) => StorageProfileTestStore.RunAsync(
        fixture,
        embedded,
        run,
        services =>
        {
            services.AddSingleton<JobStorage>(sp => new MongoStorage(
                sp.GetRequiredService<IMongoClient>(),
                sp.GetRequiredService<IMongoDatabase>().DatabaseNamespace.DatabaseName,
                new MongoStorageOptions
                {
                    CheckConnection = false,
                    SupportsCappedCollection = false,
                    CheckQueuedJobsStrategy = CheckQueuedJobsStrategy.Poll,
                    UtcDateTimeStrategies = [new ServerStatusUtcDateTimeStrategy()],
                    MigrationOptions = new MongoMigrationOptions
                    {
                        MigrationStrategy = new MigrateMongoMigrationStrategy(),
                        BackupStrategy = new NoneMongoBackupStrategy(),
                    },
                }));
            services.AddSingleton<IBackgroundJobClient>(sp =>
                new BackgroundJobClient(sp.GetRequiredService<JobStorage>()));
            services.AddScoped<DispatchSourceBuildJob>(sp =>
                new HangfireSourceBuildJobDispatcher(sp.GetRequiredService<IBackgroundJobClient>()).Invoke);
            configure?.Invoke(services);
        });

    protected static IEnumerable<Job> Enqueued(IServiceProvider services) => services.GetRequiredService<JobStorage>()
        .GetMonitoringApi()
        .EnqueuedJobs("default", 0, 100)
        .Select(entry => entry.Value.Job);
}
