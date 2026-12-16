using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Hangfire;
using Hangfire.States;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using Orleans.Configuration;
using Orleans.Storage;
using MongoDB.Driver;
using Orleans;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Database;
using Pole.Migrations;
using Skrynia;

[assembly: HostingStartup(typeof(Pole.Tests.Embedded.RestartHostingStartup))]

namespace Pole.Tests.Embedded;

public sealed class RestartHostingStartup : IHostingStartup
{
    public void Configure(IWebHostBuilder builder) => builder.ConfigureServices(services =>
        services.AddHostedService<RestartObserver>());
}

public sealed class RestartObserver(
    IServiceProvider services,
    IHostApplicationLifetime lifetime,
    IConfiguration configuration,
    ILogger<RestartObserver> logger
) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await started.Task.WaitAsync(stoppingToken);
        var directory = Environment.GetEnvironmentVariable("POLE_EMBEDDED_EVIDENCE") ??
            throw new InvalidOperationException("Missing evidence directory.");
        try
        {
            await ObserveAsync(directory, stoppingToken);
        }
        catch (Exception exception)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "failure.txt"), exception.ToString(), stoppingToken);
            Environment.ExitCode = 1;
            logger.LogError(exception, "Embedded restart proof failed");
        }
        finally
        {
            lifetime.StopApplication();
        }
    }

    private async Task ObserveAsync(string directory, CancellationToken cancellationToken)
    {
        var phase = Environment.GetEnvironmentVariable("POLE_EMBEDDED_PHASE")!;
        Require(string.IsNullOrEmpty(configuration.GetConnectionString("pole-database")), "No MongoDB URI");
        var environment = services.GetRequiredService<IHostEnvironment>();
        Require(environment.ApplicationName == "Pole.Server", "Production application name");
        Require(File.Exists(Path.Combine(environment.ContentRootPath, "appsettings.json")), "Production content root");
        var endpoints = services.GetRequiredService<IOptions<EndpointOptions>>().Value;
        Require(IPAddress.IsLoopback(endpoints.AdvertisedIPAddress), "Orleans loopback advertisement");
        Require(
            endpoints.SiloListeningEndpoint is null || IPAddress.IsLoopback(endpoints.SiloListeningEndpoint.Address),
            "Orleans loopback silo listener");
        Require(
            endpoints.GatewayListeningEndpoint is null ||
            IPAddress.IsLoopback(endpoints.GatewayListeningEndpoint.Address),
            "Orleans loopback gateway listener");
        var membership = services.GetRequiredService<IMembershipTable>();
        var grainStorage = services.GetRequiredKeyedService<IGrainStorage>(FunctionCoordinationStorage.ProviderName);
        Require(
            membership.GetType().Assembly.GetName().Name == "Orleans.Providers.MongoDB",
            "Production membership provider");
        Require(
            grainStorage.GetType().Assembly.GetName().Name == "Orleans.Providers.MongoDB",
            "Production grain storage");
        var client = services.GetRequiredService<IMongoClient>();
        Require(client.GetType().Assembly == typeof(SkryniaClient).Assembly, "Actual embedded IMongoClient");
        var ownershipRejected = false;
        try
        {
            using var secondOwner = SkryniaClient.Open(configuration["Database:FilePath"]!);
        }
        catch (SkryniaDatabaseLockedException exception)
        {
            ownershipRejected = true;
            await File.WriteAllTextAsync(
                Path.Combine(directory, $"ownership-{phase}.txt"),
                exception.ToString(),
                cancellationToken);
        }

        Require(ownershipRejected, "Second file owner is rejected");

        var healthService = services.GetRequiredService<HealthCheckService>();
        var health = await healthService.CheckHealthAsync(cancellationToken);
        var healthDeadline = Stopwatch.StartNew();
        while (health.Status != HealthStatus.Healthy && healthDeadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(200, cancellationToken);
            health = await healthService.CheckHealthAsync(cancellationToken);
        }

        Require(health.Entries["pole-database"].Status == HealthStatus.Healthy, "Database readiness read");
        using var http = new HttpClient();
        var url = configuration["Proof:ControlUrl"]!;
        var alive = await http.GetAsync($"{url}/alive", cancellationToken);
        Require(alive.IsSuccessStatusCode, "Production HTTP /alive");
        var healthResponse = await http.GetAsync($"{url}/health", cancellationToken);
        Require(healthResponse.IsSuccessStatusCode, "Production HTTP /health");
        await File.WriteAllTextAsync(
            Path.Combine(directory, $"health-{phase}.json"),
            JsonSerializer.Serialize(
                new
                {
                    httpStatus = (int)healthResponse.StatusCode,
                    health.Status,
                    entries = health.Entries.ToDictionary(
                        pair => pair.Key,
                        pair => new
                        {
                            pair.Value.Status,
                            pair.Value.Description,
                            exception = pair.Value.Exception?.ToString(),
                        }),
                },
                JsonOptions),
            cancellationToken);

        var migrations = await client.GetDatabase("pole-database")
            .GetCollection<BsonDocument>("__migrations")
            .Find(FilterDefinition<BsonDocument>.Empty)
            .ToListAsync(cancellationToken);
        var expected = services.GetServices<IMigration>().ToArray();
        Require(expected.Length > 0, "Production migration catalog is registered");
        var expectedIds = expected.Select(migration => migration is FeatureScopedMigration scoped
            ? (BsonValue)new BsonString(scoped.DurableId)
            : new BsonObjectId(migration.Id)).ToHashSet();
        Require(expectedIds.Count == expected.Length, "Production migration IDs are unique");
        Require(migrations.Count == expected.Length, "All production migrations applied");
        Require(expectedIds.SetEquals(migrations.Select(row => row["_id"])), "Exact production migration IDs applied");
        foreach (var migration in expected)
        {
            BsonValue id = migration is FeatureScopedMigration scoped ? scoped.DurableId : migration.Id;
            var row = migrations.Single(document => document["_id"].Equals(id));
            Require(row["Name"].AsString == migration.Name, "Migration name persisted");
            Require(row["Description"].AsString == migration.Description, "Migration description persisted");
            Require(row["AppliedOnUtc"].BsonType == BsonType.DateTime, "Successful migration timestamp persisted");
        }
        var ledger = string.Join("\n", migrations.Select(document => document.ToJson()).Order(StringComparer.Ordinal));
        if (phase == "1")
            await File.WriteAllTextAsync(Path.Combine(directory, "ledger.jsonl"), ledger, cancellationToken);
        else
            Require(
                ledger == await File.ReadAllTextAsync(Path.Combine(directory, "ledger.jsonl"), cancellationToken),
                "Migration ledger and timestamps unchanged after restart");

        var grainKey = new FunctionRevisionCoordinationKey("tenant-restart", "app-restart", "revision-restart");
        var grain = services.GetRequiredService<IGrainFactory>()
            .GetGrain<IFunctionRevisionCoordinatorGrain>(grainKey.ToGrainKey());
        var storage = services.GetRequiredService<JobStorage>();
        Require(storage.GetType().FullName == "Hangfire.Mongo.MongoStorage", "Production Hangfire.Mongo storage");
        Require(storage.GetMonitoringApi().Servers().Count > 0, "Production Hangfire workers running");
        var jobs = services.GetRequiredService<IBackgroundJobClient>();
        object observations;
        if (phase == "1")
        {
            var operation = Guid.NewGuid().ToString("N");
            var activation = await grain.BeginActivationAsync(new FunctionActivationBeginRequest(operation, 3));
            Require(activation.Kind == FunctionActivationBeginDecisionKind.Granted, "Activation granted");
            var lease = activation.Lease!;
            var snapshot = await grain.GetSnapshotAsync();
            Require(snapshot.ActivationIntent?.LeaseId == lease.LeaseId, "Persisted activation visible");
            var payload = $"restart-job-{Guid.NewGuid():N}";
            var executionFile = Path.Combine(directory, "job-executions.jsonl");
            var id = jobs.Schedule(() => RestartJob.Execute(payload, executionFile), TimeSpan.FromDays(1));
            using var connection = storage.GetConnection();
            var job = connection.GetJobData(id);
            Require(job.State == ScheduledState.StateName, "Job remains scheduled before restart");
            Require(!File.Exists(executionFile), "Job has not executed before restart");
            var prior = new PriorEvidence(grainKey, lease, snapshot, id, payload, executionFile);
            await WriteAsync(directory, "prior.json", prior, cancellationToken);
            observations = new { activation, snapshot, jobId = id, job.State, arguments = job.Job.Args };
        }
        else
        {
            var prior = JsonSerializer.Deserialize<PriorEvidence>(
                await File.ReadAllTextAsync(Path.Combine(directory, "prior.json"), cancellationToken))!;
            Require(prior.Key == grainKey, "Same tenant/app/revision identity");
            var reopened = await grain.GetSnapshotAsync();
            Require(reopened.Key == prior.Snapshot.Key, "Reopened grain key");
            Require(reopened.Generation == prior.Snapshot.Generation, "Reopened generation");
            Require(reopened.ActivationIntent == prior.Snapshot.ActivationIntent, "Reopened exact durable payload");
            Require(reopened.CoordinatorIncarnation != prior.Snapshot.CoordinatorIncarnation, "New process activation");
            var completed = await grain.CompleteActivationAsync(
                new FunctionActivationCompleteRequest(
                    prior.Lease.LeaseId,
                    prior.Lease.Generation,
                    FunctionCoordinationCompletionOutcome.Applied));
            Require(completed == FunctionActivationCompleteDecision.Completed, "Continue persisted activation");
            var next = await grain.BeginActivationAsync(new FunctionActivationBeginRequest("after-restart", 4));
            Require(next.Lease?.Generation == prior.Lease.Generation + 1, "Continue with next durable generation");
            using var connection = storage.GetConnection();
            var job = connection.GetJobData(prior.JobId);
            Require(job.State == ScheduledState.StateName, "Same scheduled job survived restart");
            Require(
                job.Job.Args.SequenceEqual(new object[] { prior.Payload, prior.ExecutionFile }),
                "Same job arguments");
            Require(!File.Exists(prior.ExecutionFile), "Restart did not execute protected job");
            Require(
                jobs.ChangeState(prior.JobId, new EnqueuedState(), ScheduledState.StateName),
                "Release scheduled job");
            var deadline = Stopwatch.StartNew();
            while (connection.GetJobData(prior.JobId).State != SucceededState.StateName)
            {
                Require(deadline.Elapsed < TimeSpan.FromSeconds(60), "Job completion timeout");
                await Task.Delay(200, cancellationToken);
            }

            var details = storage.GetMonitoringApi().JobDetails(prior.JobId);
            Require(
                details.History.Count(state => state.StateName == ProcessingState.StateName) == 1,
                "One processing attempt");
            Require(details.History.Count(state => state.StateName == SucceededState.StateName) == 1, "One success");
            var executions = await File.ReadAllLinesAsync(prior.ExecutionFile, cancellationToken);
            Require(executions.Length == 1, "Exactly one job side effect");
            var execution = JsonSerializer.Deserialize<JobExecution>(executions[0])!;
            Require(execution.Payload == prior.Payload, "Exact executed payload");
            Require(execution.ProcessId == Environment.ProcessId, "Job executed in second production process");
            var recoveryJobs = await RunRecoveryJobsAsync(storage, cancellationToken);
            observations = new
            {
                recoveryJobs, reopened, completed, next, jobId = prior.JobId, arguments = job.Job.Args, details.History,
                executions
            };
        }

        var sockets = ReadOwnedSockets();
        Require(sockets.All(socket => socket.RemotePort != 27017), "No MongoDB TCP connections");
        Require(
            sockets.Any(socket => socket.State == "0A" && socket.LocalPort == endpoints.SiloPort &&
                IPAddress.IsLoopback(IPAddress.Parse(socket.LocalAddress))),
            "Actual loopback silo socket");
        if (endpoints.GatewayPort > 0)
            Require(
                sockets.Any(socket =>
                    socket.State == "0A" && socket.LocalPort == endpoints.GatewayPort &&
                    IPAddress.IsLoopback(IPAddress.Parse(socket.LocalAddress))),
                "Actual loopback gateway socket");

        await WriteAsync(
            directory,
            $"phase-{phase}.json",
            new
            {
                phase,
                environment.ApplicationName,
                environment.ContentRootPath,
                membership = membership.GetType().FullName,
                grainStorage = grainStorage.GetType().FullName,
                endpoints = new
                {
                    advertisedAddress = endpoints.AdvertisedIPAddress.ToString(),
                    siloListener = endpoints.SiloListeningEndpoint?.ToString(),
                    gatewayListener = endpoints.GatewayListeningEndpoint?.ToString(),
                },
                migrationCount = migrations.Count,
                sockets,
                processId = Environment.ProcessId,
                serverAssembly = typeof(Pole.Server.Extensions.FunctionOrleansHosting).Assembly.Location,
                skryniaAssembly = typeof(SkryniaClient).Assembly.Location,
                skryniaDllSha256 = Convert.ToHexString(
                    SHA256.HashData(File.ReadAllBytes(typeof(SkryniaClient).Assembly.Location))),
                client = client.GetType().FullName,
                storage = storage.GetType().FullName,
                ownershipRejected,
                observations,
            },
            cancellationToken);
    }

    private static async Task<Dictionary<string, string>> RunRecoveryJobsAsync(
        JobStorage storage,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>();
        using var connection = storage.GetConnection();
        foreach (var name in new[]
                     { "recover-source-build-queue", "reconcile-secret-projections", "gitops-source-recovery" })
        {
            var jobId = RecurringJob.TriggerJob(name) ??
                throw new InvalidOperationException($"Missing recurring job {name}");
            var elapsed = Stopwatch.StartNew();
            while (connection.GetJobData(jobId).State != SucceededState.StateName)
            {
                Require(elapsed.Elapsed < TimeSpan.FromSeconds(60), $"Recovery job {name} did not succeed");
                await Task.Delay(200, cancellationToken);
            }

            var history = storage.GetMonitoringApi().JobDetails(jobId).History;
            Require(
                history.Count(item => item.StateName == ProcessingState.StateName) == 1,
                $"First-attempt success for recovery job {name}");
            result.Add(name, jobId);
        }

        return result;
    }

    private static List<OwnedSocket> ReadOwnedSockets()
    {
        var inodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var descriptor in Directory.EnumerateFiles("/proc/self/fd"))
        {
            try
            {
                var target = new FileInfo(descriptor).LinkTarget;
                if (target is not null && target.StartsWith("socket:[", StringComparison.Ordinal))
                    inodes.Add(target[8..^1]);
            }
            catch (IOException)
            {
                // A background worker can close an unrelated descriptor during this snapshot.
            }
        }

        var sockets = new List<OwnedSocket>();
        foreach (var line in File.ReadLines("/proc/net/tcp").Skip(1))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (!inodes.Contains(fields[9]))
                continue;
            var local = fields[1].Split(':');
            var remote = fields[2].Split(':');
            var address = Convert.FromHexString(local[0]);
            Array.Reverse(address);
            sockets.Add(
                new OwnedSocket(
                    new IPAddress(address).ToString(),
                    Convert.ToInt32(local[1], 16),
                    Convert.ToInt32(remote[1], 16),
                    fields[3]));
        }

        return sockets;
    }

    private sealed record OwnedSocket(
        string LocalAddress,
        int LocalPort,
        int RemotePort,
        string State
    );

    private static Task WriteAsync(
        string directory,
        string name,
        object value,
        CancellationToken token) => File.WriteAllTextAsync(
        Path.Combine(directory, name),
        JsonSerializer.Serialize(value, JsonOptions),
        token);

    private static void Require(bool condition, string invariant)
    {
        if (!condition)
            throw new InvalidOperationException(invariant);
    }

    private sealed record PriorEvidence(
        FunctionRevisionCoordinationKey Key,
        FunctionActivationLease Lease,
        FunctionRevisionCoordinatorSnapshot Snapshot,
        string JobId,
        string Payload,
        string ExecutionFile
    );
}

public sealed record JobExecution(
    string Payload,
    int ProcessId
);

public static class RestartJob
{
    [AutomaticRetry(Attempts = 0)]
    public static void Execute(string payload, string path) => File.AppendAllText(
        path,
        JsonSerializer.Serialize(new JobExecution(payload, Environment.ProcessId)) + "\n");
}
