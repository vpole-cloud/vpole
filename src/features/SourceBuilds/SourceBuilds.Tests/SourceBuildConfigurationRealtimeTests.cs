// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Events.Abstractions;
using Pole.Features.Realtime.Contracts;
using Pole.Features.SourceBuilds.Application.Realtime;
using Pole.Features.SourceBuilds.Events;
using Xunit;

namespace Pole.Features.SourceBuilds.Tests;

public sealed class SourceBuildConfigurationRealtimeTests
{
    [Fact]
    public async Task ConfigurationAndJobHintsUseTheWebServiceAndTheGroupTheEventCarries()
    {
        var notices = new List<RealtimeChange>();
        PublishRealtimeChange publish = (change, _) =>
        {
            notices.Add(change);
            return Task.CompletedTask;
        };

        // The stored group travels with the event, so no lookup runs and a removed WebService changes nothing.
        await new NotifySourceBuildConfigurationChangedConsumer(publish).HandleAsync(
            new SourceBuildConfigurationChangedEvent("configuration", "web-service", "api-build", 1, "group")
            {
                EventCore = EventCore.Create("tenant"),
            });
        await new NotifySourceBuildStateChangedConsumer(publish).HandleAsync(
            new SourceBuildJobStateChangedEvent("job", "web-service", "Queued", DateTime.UnixEpoch, "group")
            {
                EventCore = EventCore.Create("tenant"),
            });

        Assert.Equal(
            [
                new RealtimeChange("source-builds", "tenant", "web-service", "group"),
                new RealtimeChange("source-builds", "tenant", "web-service", "group"),
            ],
            notices);
    }
}
