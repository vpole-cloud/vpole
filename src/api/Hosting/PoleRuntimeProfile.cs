using Microsoft.Extensions.Configuration;

namespace Pole.Hosting;

internal enum PoleRuntimeProfile { MongoDB, Embedded }

internal static class PoleProfileConfiguration
{
    public static PoleRuntimeProfile GetPoleRuntimeProfile(this IConfiguration configuration)
    {
        var profile = configuration["Pole:Profile"];
        if (profile is null || string.Equals(
                profile,
                nameof(PoleRuntimeProfile.MongoDB),
                StringComparison.OrdinalIgnoreCase))
            return PoleRuntimeProfile.MongoDB;
        if (string.Equals(profile, nameof(PoleRuntimeProfile.Embedded), StringComparison.OrdinalIgnoreCase))
            return PoleRuntimeProfile.Embedded;
        throw new InvalidOperationException("Pole:Profile must be MongoDB or Embedded.");
    }

    public static string GetEmbeddedDatabasePath(this IConfiguration configuration)
    {
        var path = configuration["Database:FilePath"];
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("Embedded requires an absolute durable Database:FilePath.");
        path = Path.GetFullPath(path);
        if (Directory.Exists(path) || Path.EndsInDirectorySeparator(path))
            throw new InvalidOperationException("Embedded Database:FilePath must name a file, not a directory.");
        return path;
    }
}
