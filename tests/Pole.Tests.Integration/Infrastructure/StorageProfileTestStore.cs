using Microsoft.Extensions.DependencyInjection;
using Skrynia;

namespace Pole.Tests.Integration.Infrastructure;

internal static class StorageProfileTestStore
{
    internal static async Task RunAsync(
        MongoReplicaSetFixture fixture,
        bool embedded,
        Func<TestDatabaseScope, IServiceProvider, Task> run,
        Action<IServiceCollection>? configure = null)
    {
        var name = "profile-" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(AppContext.BaseDirectory, name);
        if (embedded)
            Directory.CreateDirectory(path);
        try
        {
            using var skrynia = embedded ? SkryniaClient.Open(Path.Combine(path, "pole.db")) : null;
            var client = skrynia?.Client ?? fixture.Client;
            await using var database = new TestDatabaseScope(
                client.GetDatabase(name),
                dropDatabaseOnDispose: !embedded);
            await database.PrepareAsync();
            await using var provider = TestServiceProviderFactory.Create(database, configure);
            await using var scope = provider.CreateAsyncScope();
            await run(database, scope.ServiceProvider);
        }
        finally
        {
            if (embedded)
                Directory.Delete(path, recursive: true);
        }
    }
}
