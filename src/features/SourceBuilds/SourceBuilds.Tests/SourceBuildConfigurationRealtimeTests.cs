// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Events.Abstractions;
using Pole.Features.Realtime.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SourceBuilds.Application.Realtime;
using Pole.Features.SourceBuilds.Events;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.SourceBuilds.Tests;

public sealed class SourceBuildConfigurationRealtimeTests
{
    [Fact]
    public async Task ConfigurationHintUsesTenantLogicalParentWebServiceAndItsRegisteredGroup()
    {
        var notices = new List<RealtimeChange>();
        var lookups = new List<LoadRegisteredResourceRequest>();
        var registered = true;
        var consumer = new NotifySourceBuildConfigurationChangedConsumer(
                (change, _) =>
                {
                    notices.Add(change);
                    return Task.CompletedTask;
                },
                (request, _) =>
                {
                    lookups.Add(request);
                    return Task.FromResult(
                        registered
                            ? new RegisteredResource(
                                "registration",
                                request.TenantId,
                                "group",
                                request.ResourceTypeId,
                                request.ResourceId,
                                "api",
                                null,
                                DateTime.UnixEpoch,
                                DateTime.UnixEpoch)
                            : null);
                });
        var message = new SourceBuildConfigurationChangedEvent("configuration", "web-service", "api-build", 1)
        {
            EventCore = EventCore.Create("tenant"),
        };
        await consumer.HandleAsync(message);
        registered = false;
        await consumer.HandleAsync(message);

        Assert.Equal(
            [
                new RealtimeChange("source-builds", "tenant", "web-service", "group"),
                // A removed WebService has no group: the hint reaches only readers of every group.
                new RealtimeChange("source-builds", "tenant", "web-service"),
            ],
            notices);
        Assert.All(
            lookups,
            lookup => Assert.Equal(
                new LoadRegisteredResourceRequest("tenant", ResourceTypeId.Create("pole/web-service"), "web-service"),
                lookup));
    }
}
