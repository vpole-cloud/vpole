// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Events.Abstractions;
using Pole.Features.Realtime.Contracts;
using Pole.Features.ResourceDeployments.Events;
using Pole.Features.SeaweedFS.Application;
using Pole.Features.SeaweedFS.Application.Realtime;
using Pole.Features.SeaweedFS.Events;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class SeaweedFSRealtimeTests
{
    private const string Tenant = "aaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Group = "bbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Resource = "seaweedfs-resource";

    [Fact]
    public async Task Created_and_changed_hints_contain_only_tenant_resource_group_and_revision()
    {
        var hints = new List<RealtimeChange>();
        var consumer = Consumer(hints);

        await consumer.HandleAsync(
            new SeaweedFSServiceCreatedEvent(
                Resource,
                "private-name",
                Group,
                new SeaweedFSServiceSpecSnapshot("SingleNode", 10, "private-storage-profile"),
                ImmutableHashSet<string>.Empty,
                1,
                EventCore.Create(Tenant)));
        await consumer.HandleAsync(
            new SeaweedFSServiceChangedEvent(
                Resource,
                "private-name",
                Group,
                2,
                SeaweedFSChangeOperations.BucketCreated,
                EventCore.Create(Tenant),
                "private-bucket"));

        Assert.Equal(
            [
                new RealtimeChange(SeaweedFSRealtime.Topic, Tenant, Resource, Group, 1),
                new RealtimeChange(SeaweedFSRealtime.Topic, Tenant, Resource, Group, 2),
            ],
            hints);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(hints));
    }

    [Fact]
    public async Task Deployment_hints_are_filtered_by_provider_type()
    {
        var hints = new List<RealtimeChange>();
        var consumer = Consumer(hints);

        Task Send(string type) => consumer.HandleAsync(
            new ResourceDeploymentFailedEvent(
                "deployment",
                type,
                Resource,
                "cell",
                4,
                "Apply",
                "private-failure",
                true,
                6)
            {
                EventCore = EventCore.Create(Tenant),
                ResourceGroupId = Group,
            });

        await Send("pole/redis");
        Assert.Empty(hints);
        await Send("pole/seaweedfs");
        Assert.Equal(new RealtimeChange(SeaweedFSRealtime.Topic, Tenant, Resource, Group, 6, 4), Assert.Single(hints));
        Assert.DoesNotContain("private-failure", JsonSerializer.Serialize(hints));
    }

    [Fact]
    public void Registers_its_tenant_topic_once()
    {
        var services = new ServiceCollection();
        services.AddSeaweedFSFeature();

        Assert.Equal(
            new RealtimeTopic(SeaweedFSRealtime.Topic, RealtimeScope.Tenant),
            Assert.Single(
                services.Where(descriptor => descriptor.ServiceType == typeof(RealtimeTopic))
                    .Select(descriptor => descriptor.ImplementationInstance)));
    }

    private static NotifySeaweedFSChangedConsumer Consumer(List<RealtimeChange> hints) => new((change, _) =>
    {
        hints.Add(change);
        return Task.CompletedTask;
    });
}
