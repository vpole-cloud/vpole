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
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Events;
using Pole.Features.SeaweedFS.Tests.Infrastructure;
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

        await consumer.Consume(
            TestConsumeContext.Create(
                new SeaweedFSServiceCreatedEvent(
                    Resource,
                    "private-name",
                    Group,
                    new SeaweedFSServiceSpecSnapshot("SingleNode", 10, "private-storage-profile"),
                    ImmutableHashSet<string>.Empty,
                    1,
                    EventCore.Create(Tenant))));
        await consumer.Consume(
            TestConsumeContext.Create(
                new SeaweedFSServiceChangedEvent(
                    Resource,
                    "private-name",
                    Group,
                    2,
                    SeaweedFSChangeOperations.BucketCreated,
                    EventCore.Create(Tenant),
                    "private-bucket")));

        Assert.Equal(
            [
                new RealtimeChange(SeaweedFSRealtime.Topic, Tenant, Resource, Group, 1),
                new RealtimeChange(SeaweedFSRealtime.Topic, Tenant, Resource, Group, 2),
            ],
            hints);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(hints));
    }

    [Theory]
    [InlineData("requested")]
    [InlineData("deletion-requested")]
    [InlineData("started")]
    [InlineData("applied")]
    [InlineData("failed")]
    [InlineData("deleted")]
    public async Task Every_deployment_event_is_consumed_and_filtered_by_provider_type(string operation)
    {
        var hints = new List<RealtimeChange>();
        var consumer = Consumer(hints);

        await SendAsync(consumer, operation, "pole/redis");
        Assert.Empty(hints);
        await SendAsync(consumer, operation, "pole/seaweedfs");
        Assert.Equal(new RealtimeChange(SeaweedFSRealtime.Topic, Tenant, Resource, Group, 6, 4), Assert.Single(hints));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(hints));
    }

    [Fact]
    public async Task Historical_requests_without_a_provider_invalidate_tenant_reads_broadly()
    {
        var hints = new List<RealtimeChange>();
        var payload
            = "{\"resourceDeploymentId\":\"deployment\",\"runtimeCellId\":\"cell\",\"generation\":4,\"resourceRevision\":6,\"eventCore\":{\"tenantId\":\"" +
            Tenant + "\"}}";
        await Consumer(hints)
            .HandleAsync(
                JsonSerializer.Deserialize<ResourceDeploymentReconciliationRequestedEvent>(
                    payload,
                    EventExtensions.SerializerOptions)!);
        Assert.Equal(
            new RealtimeChange(SeaweedFSRealtime.Topic, Tenant, Revision: 6, Generation: 4),
            Assert.Single(hints));
    }

    [Fact]
    public void Registers_its_resource_group_topic_once()
    {
        var services = new ServiceCollection();
        services.AddSeaweedFSFeature();

        Assert.Equal(
            RealtimeTopic.GroupScoped<SeaweedFSService>(SeaweedFSRealtime.Topic, SeaweedFSPermissions.Read),
            Assert.Single(
                services.Where(descriptor => descriptor.ServiceType == typeof(RealtimeTopic))
                    .Select(descriptor => descriptor.ImplementationInstance)));
    }

    private static Task SendAsync(
        NotifySeaweedFSChangedConsumer consumer,
        string operation,
        string type)
    {
        var core = EventCore.Create(Tenant);
        return operation switch
        {
            "requested" => consumer.Consume(
                TestConsumeContext.Create(
                    new ResourceDeploymentReconciliationRequestedEvent("deployment", "cell", 4, 6)
                    {
                        EventCore = core, ResourceType = type, ResourceId = Resource, ResourceGroupId = Group
                    })),
            "deletion-requested" => consumer.Consume(
                TestConsumeContext.Create(
                    new ResourceDeploymentDeletionRequestedEvent("deployment", "cell", 4, 6)
                    {
                        EventCore = core, ResourceType = type, ResourceId = Resource, ResourceGroupId = Group
                    })),
            "started" => consumer.Consume(
                TestConsumeContext.Create(
                    new ResourceDeploymentReconciliationStartedEvent(
                        "deployment",
                        type,
                        Resource,
                        Group,
                        "cell",
                        4,
                        "Apply",
                        6) { EventCore = core })),
            "applied" => consumer.Consume(
                TestConsumeContext.Create(
                    new ResourceDeploymentAppliedEvent("deployment", type, Resource, "cell", 4, 6)
                    {
                        EventCore = core, ResourceGroupId = Group
                    })),
            "failed" => consumer.Consume(
                TestConsumeContext.Create(
                    new ResourceDeploymentFailedEvent(
                        "deployment",
                        type,
                        Resource,
                        "cell",
                        4,
                        "Apply",
                        "private-failure",
                        true,
                        6) { EventCore = core, ResourceGroupId = Group })),
            "deleted" => consumer.Consume(
                TestConsumeContext.Create(
                    new ResourceDeploymentDeletedEvent("deployment", type, Resource, "cell", 4, 6)
                    {
                        EventCore = core, ResourceGroupId = Group
                    })),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
    }

    private static NotifySeaweedFSChangedConsumer Consumer(List<RealtimeChange> hints) => new((change, _) =>
    {
        hints.Add(change);
        return Task.CompletedTask;
    });
}
