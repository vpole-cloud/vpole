using Microsoft.Extensions.Diagnostics.HealthChecks;
using MongoDB.Driver;
using MongoDB.Bson;
using Pole.Architecture;
using Pole.Hosting;
using Pole.Platform.Hosting;
using Hangfire.Mongo;
using Hangfire.Mongo.Migration.Strategies.Backup;
using Hangfire.Mongo.UtcDateTime;
using Skrynia;

namespace Pole.Server.Extensions;

internal static class PolePersistenceHosting
{
    public static IHostApplicationBuilder AddPolePersistence(
        this IHostApplicationBuilder builder,
        PoleRuntimeProfile profile)
    {
        switch (profile)
        {
            case PoleRuntimeProfile.MongoDB:
                builder.AddMongoDBClient("pole-database");
                break;
            case PoleRuntimeProfile.Embedded:
                var path = builder.Configuration.GetEmbeddedDatabasePath();
                builder.Services.AddSingleton(services =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    return SkryniaClient.Open(
                        path,
                        new SkryniaOptions
                        {
                            LoggerFactory = services.GetRequiredService<ILoggerFactory>(),
                        });
                });
                builder.Services.AddSingleton<IMongoClient>(services =>
                    services.GetRequiredService<SkryniaClient>().Client);
                builder.Services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("pole-database");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(profile), profile, "Unknown database provider.");
        }

        return builder;
    }

    public static IServiceCollection AddPoleScheduling(
        this IServiceCollection services,
        IConfiguration configuration,
        PoleRuntimeProfile profile)
    {
        if (profile != PoleRuntimeProfile.Embedded)
            return services.AddHangfireWithMongo(configuration);

        return services.AddHangfireWithMongo(
            configuration,
            options =>
            {
                options.CheckQueuedJobsStrategy = CheckQueuedJobsStrategy.Poll;
                options.SupportsCappedCollection = false;
                options.MigrationOptions.BackupStrategy = new NoneMongoBackupStrategy();
                options.UtcDateTimeStrategies = [new ServerStatusUtcDateTimeStrategy()];
            });
    }
}

internal sealed class DatabaseReadinessCheck(
    IMongoClient client
) : IHealthCheck
{
    [ViolateArchitecture(
        ArchitectureRules.RawBson,
        "Ping is a MongoDB protocol command with a driver-owned response, not a persisted application model.")]
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        await client.GetDatabase("pole-database")
            .RunCommandAsync<BsonDocument>(
                new JsonCommand<BsonDocument>("{ ping: 1 }"),
                cancellationToken: cancellationToken);
        return HealthCheckResult.Healthy();
    }
}
