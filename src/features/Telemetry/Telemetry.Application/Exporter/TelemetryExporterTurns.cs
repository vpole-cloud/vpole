// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Exporter;

/// <summary>Collects changes for the exporter that all tenants share, and gives its turns to one server at a time.</summary>
public sealed class TelemetryExporterTurns(
    IMongoCollection<TelemetryExporterSchedule> schedules,
    TimeProvider time
)
{
    // The lease is longer, so that a server that is only slow cannot meet the next one.
    private static readonly TimeSpan LongestTurn = TimeSpan.FromMinutes(2);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>A change that may give the exporter another configuration.</summary>
    /// <param name="urgent">Access to a credential was revoked, or the cluster settings changed.</param>
    /// <param name="ct">Cancels the write.</param>
    public Task RecordChangeAsync(bool urgent, CancellationToken ct) =>
        UpdateAsync(schedule => schedule.Change(urgent, Now), ct);

    /// <summary>The <see cref="RunTelemetryExporterPass" /> contract.</summary>
    public async Task<bool> RunAsync(
        Func<TelemetryExporterPass, CancellationToken, Task<TelemetryExporterPassResult>> work,
        CancellationToken ct)
    {
        var schedule = await LoadAsync(ct);
        var turn = schedule.DueAt(Now);
        if (turn == TelemetryExporterTurn.None || !await TryReplaceAsync(schedule, schedule.Claim(Now), ct))
            return false;

        TelemetryExporterPassResult result;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(LongestTurn);
            result = await work(new TelemetryExporterPass(turn == TelemetryExporterTurn.Full), limit.Token);
        }
        catch
        {
            // Also when the server stops: another one can then continue at once.
            await UpdateAsync(current => current.Fail(Now), CancellationToken.None);
            throw;
        }

        await UpdateAsync(
            current => turn == TelemetryExporterTurn.Full
                ? current.CompleteFull(schedule.Changes, result.RolledOut, result.Settled, Now)
                : current.CompleteObservation(result.RolledOut, result.Settled, Now),
            CancellationToken.None);
        return true;
    }

    private async Task UpdateAsync(
        Func<TelemetryExporterSchedule, TelemetryExporterSchedule> change,
        CancellationToken ct)
    {
        while (true)
        {
            var current = await LoadAsync(ct);
            if (await TryReplaceAsync(current, change(current), ct))
                return;
        }
    }

    private async Task<TelemetryExporterSchedule> LoadAsync(CancellationToken ct) =>
        await schedules.Find(TelemetryExporterScheduleFilters.Only()).FirstOrDefaultAsync(ct) ??
        TelemetryExporterSchedule.Initial;

    private async Task<bool> TryReplaceAsync(
        TelemetryExporterSchedule current,
        TelemetryExporterSchedule next,
        CancellationToken ct)
    {
        if (current.Revision > 0)
            return (await schedules.ReplaceOneAsync(
                TelemetryExporterScheduleFilters.AtRevision(current),
                next,
                cancellationToken: ct)).MatchedCount == 1;
        try
        {
            await schedules.InsertOneAsync(next, cancellationToken: ct);
            return true;
        }
        catch (MongoWriteException exception) when (MongoDuplicateKey.IsForIdIndex(
                                                        exception,
                                                        TelemetryCollections.ExporterSchedules))
        {
            return false;
        }
    }
}
