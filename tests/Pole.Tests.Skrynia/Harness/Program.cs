namespace Pole.SkryniaHarness;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        if (args is not [var databasePath, var signalDirectory, var mode] || mode is not ("before" or "after"))
            throw new ArgumentException("Expected DATABASE_PATH SIGNAL_DIRECTORY before|after.");
        await using var app
            = await HarnessHttpHost.StartAsync(new HarnessHostOptions(databasePath, signalDirectory, mode == "before"));
        await app.WaitForShutdownAsync();
    }
}
