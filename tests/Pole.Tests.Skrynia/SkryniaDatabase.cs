using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.SkryniaHarness;

namespace Pole.Tests.Skrynia;

internal sealed class SkryniaDatabase : IDisposable
{
    public string DirectoryPath { get; } = Path.Combine(
        Environment.GetEnvironmentVariable("POLE_SKRYNIA_ARTIFACTS") ??
        Path.Combine(AppContext.BaseDirectory, "sqlite"),
        "migrations-" + Guid.NewGuid().ToString("N"));

    public string FilePath => Path.Combine(DirectoryPath, "pole.sqlite");
    public ServiceProvider Services { get; private set; }
    public IMongoDatabase Database => Services.GetRequiredService<IMongoDatabase>();

    public SkryniaDatabase()
    {
        Directory.CreateDirectory(DirectoryPath);
        Services = CreateServices();
    }

    public void Reopen()
    {
        Services.Dispose();
        Services = CreateServices();
    }

    private ServiceProvider CreateServices() => new ServiceCollection()
        .AddHarness(FilePath, HarnessComposition.Configuration())
        .BuildServiceProvider(validateScopes: true);

    public void Dispose()
    {
        Services.Dispose();
        if (Environment.GetEnvironmentVariable("POLE_SKRYNIA_KEEP_ARTIFACTS") != "1")
            Directory.Delete(DirectoryPath, recursive: true);
    }
}
