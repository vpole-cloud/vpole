using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MongoDB.Bson;
using Pole.Testing;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using MongoDB.Driver;
using Skrynia;

namespace Pole.Tests.E2E.Infrastructure;

public sealed partial class PoleE2EFixture
{
    private SkryniaClient? _offlineOwner;
    private int _offlineLeaseCount;
    private int? _stoppedDatabaseProcessId;

    // The serial fixture may nest metadata helpers. They share one offline owner; none may
    // issue API requests while leased. MongoDB retains its existing live instrumentation.
    private async Task<DatabaseLease> LeaseGitOpsDatabaseAsync(CancellationToken ct)
    {
        var app = _application ?? throw new InvalidOperationException("The E2E graph is not initialized.");
        if (_databaseProfile == "MongoDB")
        {
            var connection = await app.GetConnectionStringAsync("pole-database", ct);
            return new DatabaseLease(new MongoClient(connection).GetDatabase("pole-database"), null);
        }

        if (_offlineOwner is not null)
        {
            _offlineLeaseCount++;
            return new DatabaseLease(_offlineOwner.Client.GetDatabase("pole-database"), ReleaseOfflineDatabaseAsync);
        }

        using var timing = _timings.Measure("fixture.e2e.embedded.offline-checkpoint.open");
        var stopRequested = false;
        try
        {
            if (!app.ResourceNotifications.TryGetCurrentState("pole-server", out var before))
                throw new InvalidOperationException("The owning Embedded server has no lifecycle snapshot.");
            var processId = DatabaseServerProcessId(before.Snapshot);
            using var process = Process.GetProcessById(processId);
            process.EnableRaisingEvents = true;
            var processStarted = process.StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            _stoppedDatabaseProcessId = processId;
            RecordDatabaseCheckpoint("stop-intent", processId, processStarted, before.Snapshot.State?.Text);
            stopRequested = true;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stop.CancelAfter(TimeSpan.FromMinutes(1));
            var stopped = await app.ResourceCommands.ExecuteCommandAsync(
                "pole-server", KnownResourceCommands.StopCommand, stop.Token);
            RecordDatabaseCheckpoint("stop-command-completed", processId, processStarted,
                app.ResourceNotifications.TryGetCurrentState("pole-server", out var afterCommand)
                    ? afterCommand.Snapshot.State?.Text : null, stopped.Success, stopped.Canceled);
            if (stopped.Canceled)
                throw new InvalidOperationException("The owning Embedded server stop was canceled.");
            // DCP may publish Unknown after the supervised process has exited. Wait for
            // this captured OS process instance, rather than a missing terminal notification.
            await process.WaitForExitAsync(stop.Token);
            RecordDatabaseCheckpoint("supervised-process-exited", processId, processStarted, null);
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    _offlineOwner = SkryniaClient.Open(_embeddedDatabasePath!);
                    RecordDatabaseCheckpoint("exclusive-store-lease-acquired", processId, processStarted, null);
                    break;
                }
                catch (SkryniaDatabaseLockedException) when (elapsed.Elapsed < TimeSpan.FromSeconds(30))
                {
                    // The supervised launcher may exit before its child releases the store.
                    // Open refuses ownership until the exclusive lease is actually available.
                    // Never remove the lock marker or inspect a live store through another owner.
                    await Task.Delay(100, ct);
                }
            }

            _offlineLeaseCount = 1;
            return new DatabaseLease(_offlineOwner.Client.GetDatabase("pole-database"), ReleaseOfflineDatabaseAsync);
        }
        catch (Exception failure)
        {
            _offlineOwner?.Dispose();
            _offlineOwner = null;
            _offlineLeaseCount = 0;
            if (stopRequested)
            {
                try
                {
                    await RestoreEmbeddedServerAsync();
                }
                catch (Exception restoration)
                {
                    throw new AggregateException("Embedded offline checkpoint and restoration failed.",
                        failure, restoration);
                }
            }
            throw;
        }
    }

    private async ValueTask ReleaseOfflineDatabaseAsync()
    {
        if (--_offlineLeaseCount > 0)
            return;
        using var timing = _timings.Measure("fixture.e2e.embedded.offline-checkpoint.close");
        // Only start a new Pole process after Dispose positively released this owner.
        // If disposal itself fails, retain the owner and fail closed for fixture teardown.
        _offlineOwner?.Dispose();
        _offlineOwner = null;
        RecordDatabaseCheckpoint("exclusive-store-lease-released", _stoppedDatabaseProcessId, null, null);
        await RestoreEmbeddedServerAsync();
    }

    private async Task RestoreEmbeddedServerAsync()
    {
        using var restore = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var app = _application ?? throw new InvalidOperationException("The E2E graph is not initialized.");
        var started = await app.ResourceCommands.ExecuteCommandAsync(
            "pole-server", KnownResourceCommands.StartCommand, restore.Token);
        if (!started.Success)
            throw new InvalidOperationException("The Embedded server could not restart after its offline checkpoint.");
        await app.ResourceNotifications.WaitForResourceAsync("pole-server", KnownResourceStates.Running, restore.Token);
        await WaitForRequiredResourceHealthyAsync("pole-server", restore.Token);
        using var client = app.CreateHttpClient("pole-server", "http");
        await TestWait.UntilAsync(async token =>
        {
            if (!app.ResourceNotifications.TryGetCurrentState("pole-server", out var current) ||
                DatabaseServerProcessId(current.Snapshot) == _stoppedDatabaseProcessId)
                return false;
            try
            {
                using var response = await client.GetAsync("/health", token);
                if (response.StatusCode != HttpStatusCode.OK)
                    return false;
            }
            catch (HttpRequestException)
            {
                return false;
            }
            RecordDatabaseCheckpoint("new-process-ready", DatabaseServerProcessId(current.Snapshot),
                current.Snapshot.StartTimeStamp?.ToString("O"), current.Snapshot.State?.Text);
            return true;
        }, TimeSpan.FromMinutes(1), "The restarted Embedded owner did not prove fresh API readiness.", restore.Token);
    }

    private static int DatabaseServerProcessId(CustomResourceSnapshot snapshot)
    {
        var values = snapshot.Properties.Where(property => property.Name == "executable.pid")
            .Select(property => property.Value).ToArray();
        if (values.Length != 1 || !int.TryParse(Convert.ToString(values[0], CultureInfo.InvariantCulture),
                NumberStyles.None, CultureInfo.InvariantCulture, out var processId) || processId <= 0)
            throw new InvalidOperationException("The owning Embedded server PID is unavailable.");
        return processId;
    }

    private static void RecordDatabaseCheckpoint(
        string stage,
        int? processId,
        string? processStarted,
        string? state,
        bool? commandSucceeded = null,
        bool? commandCanceled = null)
    {
        var directory = Environment.GetEnvironmentVariable("POLE_E2E_EVIDENCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory))
            return;
        try
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "embedded-checkpoints.jsonl"),
                JsonSerializer.Serialize(new
                {
                    utc = DateTimeOffset.UtcNow, stage, processId, processStarted,
                    state = state switch
                    {
                        null => null,
                        "Running" or "Unknown" or "Finished" or "Exited" or "Stopping" or "Starting" => state,
                        _ => "Other",
                    },
                    commandSucceeded, commandCanceled,
                }) + Environment.NewLine);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // Optional fixed-scalar diagnostics must not replace a scenario failure.
        }
    }

    private async Task CaptureAndRemoveEmbeddedDatabaseAsync()
    {
        var evidenceDirectory = Environment.GetEnvironmentVariable("POLE_E2E_EVIDENCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(evidenceDirectory))
            evidenceDirectory = Path.Combine(RepositoryPaths.FindRoot(), "bin", "issue-101-e2e-parity", "identity");
        Directory.CreateDirectory(evidenceDirectory);
        long? migrations = null;
        var releasedOwner = false;
        if (_embeddedDatabasePath is not null && File.Exists(_embeddedDatabasePath))
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var elapsed = Stopwatch.StartNew();
            SkryniaClient owner;
            while (true)
            {
                try
                {
                    owner = SkryniaClient.Open(_embeddedDatabasePath);
                    break;
                }
                catch (SkryniaDatabaseLockedException) when (elapsed.Elapsed < TimeSpan.FromSeconds(30))
                {
                    await Task.Delay(100, budget.Token);
                }
            }

            using (owner)
            {
                migrations = await owner.Client.GetDatabase("pole-database")
                    .GetCollection<BsonDocument>("__migrations")
                    .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: budget.Token);
                releasedOwner = true;
            }
            // The unique directory contains only this fixture's disposable store. Its sole
            // diagnostic owner has also released the lease before any files are removed.
            Directory.Delete(Path.GetDirectoryName(_embeddedDatabasePath)!, recursive: true);
        }

        await File.WriteAllTextAsync(
            Path.Combine(evidenceDirectory, "profile-" + Identity.RunId + ".json"),
            JsonSerializer.Serialize(new
            {
                profile = _databaseProfile,
                Identity.WorktreeId,
                Identity.RunId,
                skryniaAssemblySha256 = Convert.ToHexString(
                    SHA256.HashData(await File.ReadAllBytesAsync(typeof(SkryniaClient).Assembly.Location)))
                    .ToLowerInvariant(),
                migrations,
                releasedOwner,
                ownedEmbeddedFilesRemoved = _embeddedDatabasePath is null || !File.Exists(_embeddedDatabasePath),
            }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed class DatabaseLease(IMongoDatabase database, Func<ValueTask>? release) : IAsyncDisposable
    {
        public IMongoDatabase Database { get; } = database;
        public ValueTask DisposeAsync() => release?.Invoke() ?? ValueTask.CompletedTask;
    }
}
