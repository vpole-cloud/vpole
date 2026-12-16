using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Platform.Hosting;
using Pole.Server.Extensions;
using Skrynia;

namespace Pole.SkryniaHarness;

public static class HarnessComposition
{
    public const string DatabaseName = "pole-database";
    public const string TenantId = "6a0100000000000000000001";
    public const string OtherTenantId = "6a0100000000000000000002";
    public const string UserId = "skrynia-http-test-user";
    public const string Email = "skrynia-http@example.test";

    public static IConfiguration Configuration(string? keyPath = null) => new ConfigurationBuilder()
        .AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Realtime:Enabled"] = "false",
                ["DeploymentTargets:Bootstrap:Enabled"] = "false",
                ["kubernetes:NamespaceNamePrefix"] = "skrynia-test",
                ["EnvelopeEncryption:ActiveProviderId"] = "local-key-file",
                ["EnvelopeEncryption:LocalKeyFile:ActiveKeyId"] = "skrynia-test",
                ["EnvelopeEncryption:LocalKeyFile:ActiveKeyVersion"] = "1",
                ["EnvelopeEncryption:LocalKeyFile:Keys:0:Id"] = "skrynia-test",
                ["EnvelopeEncryption:LocalKeyFile:Keys:0:Version"] = "1",
                ["EnvelopeEncryption:LocalKeyFile:Keys:0:Path"] = keyPath,
                // Do not compose Hangfire scheduling or a broker in this persistence slice.
                // An unset optional trigger interval keeps the production delivery loop idle.
                ["Outbox:ProcessingTriggerInterval"] = null
            })
        .Build();

    public static IServiceCollection AddHarness(
        this IServiceCollection services,
        string databasePath,
        IConfiguration configuration)
    {
        services.AddLogging();
        services.AddSingleton(configuration);
        services.AddSingleton<SkryniaClient>(_ => SkryniaClient.Open(databasePath));
        services.AddSingleton<IMongoClient>(provider => provider.GetRequiredService<SkryniaClient>().Client);
        // Use the real registration entry points. Migration catalog inputs belong to these
        // production methods, including Redis/Postgres feature-scoped durable identities.
        return services.AddPolePlatform(configuration, [], [], []).AddServiceMigrations();
    }
}
