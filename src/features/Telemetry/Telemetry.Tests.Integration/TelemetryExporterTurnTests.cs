// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Events.Abstractions;
using Pole.Features.Secrets.Events;
using Pole.Features.Telemetry.Application.Consumers;
using Pole.Features.Telemetry.Application.Exporter;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Testing;
using Xunit;
using static Pole.Features.Telemetry.Tests.Integration.TelemetryTestSetup;

namespace Pole.Features.Telemetry.Tests.Integration;

[Collection(TelemetryMongoCollection.Collection)]
public sealed class TelemetryExporterTurnTests(
    MongoReplicaSetFixture mongo
) : IAsyncLifetime
{
    private readonly TelemetryTestSetup setup = new(mongo);

    private IMongoCollection<TelemetryExporterSchedule> Schedules =>
        mongo.Database.GetCollection<TelemetryExporterSchedule>("TelemetryExporterSchedules");

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Servers_that_ask_at_the_same_time_get_one_turn()
    {
        await using var host = await setup.StartAsync();
        var running = 0;
        var together = 0;

        var turns = await Task.WhenAll(
            Enumerable.Range(0, 8)
                .Select(_ => RunAsync(async pass =>
                {
                    Assert.True(pass.MayReplaceConfiguration);
                    together = Math.Max(together, Interlocked.Increment(ref running));
                    await Task.Delay(300);
                    Interlocked.Decrement(ref running);
                    return new TelemetryExporterPassResult(true, true);
                })));

        Assert.Single(turns, turn => turn);
        Assert.Equal(1, together);
        Assert.False(await RunAsync(_ => throw new InvalidOperationException("No turn is due.")));

        async Task<bool> RunAsync(Func<TelemetryExporterPass, Task<TelemetryExporterPassResult>> work)
        {
            await using var scope = host.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<RunTelemetryExporterPass>()((pass, _) => work(pass));
        }
    }

    [Fact]
    public async Task A_failed_turn_keeps_the_changes_and_frees_the_lease()
    {
        await using var host = await setup.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var turns = scope.ServiceProvider.GetRequiredService<TelemetryExporterTurns>();
        await Task.WhenAll(Enumerable.Range(0, 10).Select(index => turns.RecordChangeAsync(index == 3, default)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => turns.RunAsync(
            (_, _) => throw new InvalidOperationException("The cluster does not answer."),
            default));

        var schedule = await Schedules.Find(_ => true).SingleAsync();
        Assert.Equal((10, true), (schedule.Changes!.Count, schedule.Changes.Urgent));
        Assert.Equal(DateTime.UnixEpoch, schedule.LeaseExpiresAtUtc);
        Assert.True(schedule.RetryAtUtc > DateTime.UtcNow);
    }

    [Fact]
    public async Task Only_a_platform_administrator_sees_the_installation_check()
    {
        const string path = "/api/v1/platform/telemetry/collector";
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        using var refused = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        client.DefaultRequestHeaders.Remove(TenantHeaders.TenantId);
        client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
        var status = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("ChartNotInstalled", status.GetProperty("problems")[0].GetString());
    }

    [Fact]
    public async Task Only_revoked_access_to_a_secret_of_a_destination_is_urgent()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        using var created = await client.PostAsJsonAsync(
            Route,
            Body(placement, Settings(placement.SecretId)));
        created.EnsureSuccessStatusCode();
        await using var scope = host.Services.CreateAsyncScope();
        var consumer = ActivatorUtilities.CreateInstance<ScheduleExporterOnSecretAccessRevoked>(scope.ServiceProvider);

        await consumer.Handle(Changed(placement.SecretId, new SecretRotated()));
        await consumer.Handle(Changed(ObjectId.GenerateNewId().ToString(), Revoked()));
        Assert.Empty(await Schedules.Find(_ => true).ToListAsync());

        await consumer.Handle(Changed(placement.SecretId, Revoked()));
        Assert.True((await Schedules.Find(_ => true).SingleAsync()).Changes!.Urgent);

        SecretBindingRemoved Revoked() => new(ObjectId.GenerateNewId().ToString());

        SecretChangedEvent Changed(string secretId, SecretChange change) => new(
            secretId,
            placement.GroupId,
            1,
            2,
            change,
            "exporter",
            EventCore.Create(TestPlatformDefaults.TenantId));
    }
}
