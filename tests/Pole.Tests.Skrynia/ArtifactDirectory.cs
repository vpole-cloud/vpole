namespace Pole.Tests.Skrynia;

internal sealed class ArtifactDirectory : IDisposable
{
    public string Path { get; }
    public string DatabasePath => System.IO.Path.Combine(Path, "pole.sqlite");

    public ArtifactDirectory(string label)
    {
        var root = Environment.GetEnvironmentVariable("POLE_SKRYNIA_ARTIFACTS") ??
            System.IO.Path.Combine(AppContext.BaseDirectory, "sqlite");
        Path = System.IO.Path.Combine(root, label + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        if (Environment.GetEnvironmentVariable("POLE_SKRYNIA_KEEP_ARTIFACTS") != "1")
            Directory.Delete(Path, recursive: true);
    }
}
