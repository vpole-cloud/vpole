using System.Text.Json;

namespace Pole.SkryniaHarness;

public sealed record ReadySignal(
    int ProcessId,
    string Address,
    int MigrationCount,
    string LedgerJson
);

public sealed record StagedSignal(
    int ProcessId,
    string GroupId,
    string ScopeId,
    string OutboxId,
    string TenantId,
    string EventType
);

public sealed record HarnessHostOptions(
    string DatabasePath,
    string SignalDirectory,
    bool PauseBeforeCommit
);

public static class HarnessSignals
{
    public static void Write<T>(string path, T signal)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var file = new FileStream(
                   temporary,
                   FileMode.CreateNew,
                   FileAccess.Write,
                   FileShare.None,
                   4096,
                   FileOptions.WriteThrough))
        {
            file.Write(JsonSerializer.SerializeToUtf8Bytes(signal));
            file.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }
}
