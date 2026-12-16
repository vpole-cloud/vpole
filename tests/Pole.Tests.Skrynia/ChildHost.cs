using System.Diagnostics;
using System.Text.Json;
using Pole.SkryniaHarness;

namespace Pole.Tests.Skrynia;

internal sealed class ChildHost : IAsyncDisposable
{
    private readonly Process _process;
    private readonly string _directory;
    private readonly Task<string> _stdout;
    private readonly Task<string> _stderr;
    public int Id => _process.Id;
    public bool HasExited => _process.HasExited;

    public ChildHost(ArtifactDirectory directory, string mode)
    {
        _directory = directory.Path;
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = directory.Path,
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(System.IO.Path.Combine(AppContext.BaseDirectory, "Harness", "Pole.SkryniaHarness.dll"));
        start.ArgumentList.Add(directory.DatabasePath);
        start.ArgumentList.Add(directory.Path);
        start.ArgumentList.Add(mode);
        _process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the HTTP child host.");
        _stdout = _process.StandardOutput.ReadToEndAsync();
        _stderr = _process.StandardError.ReadToEndAsync();
    }

    public async Task<T> WaitForSignal<T>(string name)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var path = System.IO.Path.Combine(_directory, name);
        while (!File.Exists(path))
        {
            if (_process.HasExited)
                throw new InvalidOperationException(
                    $"Child {_process.Id} exited {_process.ExitCode}: {await _stdout}\n{await _stderr}");
            await Task.Delay(25, timeout.Token);
        }

        return JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(path, timeout.Token)) ??
            throw new InvalidOperationException("Empty child signal: " + path);
    }

    public async Task<int> KillAsync()
    {
        if (_process.HasExited)
            throw new InvalidOperationException("The host exited before the deterministic SIGKILL boundary.");
        _process.Kill(); // Unix Process.Kill sends SIGKILL; no graceful disposal runs in the child.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await _process.WaitForExitAsync(timeout.Token);
        await SaveLogs();
        return _process.ExitCode;
    }

    private async Task SaveLogs()
    {
        await File.WriteAllTextAsync(System.IO.Path.Combine(_directory, "host.stdout.log"), await _stdout);
        await File.WriteAllTextAsync(System.IO.Path.Combine(_directory, "host.stderr.log"), await _stderr);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
            await KillAsync();
        else
            await SaveLogs();
        _process.Dispose();
    }
}
