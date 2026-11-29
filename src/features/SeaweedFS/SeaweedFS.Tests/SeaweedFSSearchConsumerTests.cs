// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Events.Abstractions;
using Pole.Features.Search.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Search;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Events;
using Pole.Features.SeaweedFS.Tests.Infrastructure;
using Xunit;
using static Pole.Features.SeaweedFS.Tests.Infrastructure.SeaweedFSKubernetesScenario;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class SeaweedFSSearchConsumerTests
{
    [Fact]
    public async Task Projection_contains_only_tenant_scoped_metadata()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        scenario.Instance = scenario.Instance with { Tags = ["blue"], Revision = 7 };
        var calls = await ConsumeAsync(scenario, Created(scenario));

        var (operation, value, revision) = Assert.Single(calls);
        var snapshot = Assert.IsType<SearchProjectionSnapshot>(value);
        Assert.Equal(("create", 7L), (operation, revision));
        Assert.Equal(
            new SearchProjectionIdentity(
                scenario.Instance.TenantId,
                SeaweedFSResourceDeployment.ResourceType,
                scenario.Instance.Id),
            snapshot.Identity);
        Assert.Equal(
            ["media", scenario.Instance.Id, "blue"],
            snapshot.Fields.Select(field => field.Value));
        Assert.DoesNotContain(scenario.Instance.AdminSecretId, snapshot.ToString());
    }

    [Theory]
    [InlineData("prepared", "update")]
    [InlineData("active", "update")]
    [InlineData("deleting", "update")]
    [InlineData("purging", "update")]
    [InlineData("deleted", "delete")]
    public async Task Changes_follow_the_durable_lifecycle_instead_of_the_event(string state, string expected)
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        scenario.Instance = scenario.Instance with
        {
            Revision = 9,
            Lifecycle = state switch
            {
                "prepared" => new PreparedSeaweedFSLifecycle(),
                "active" => new ActiveSeaweedFSLifecycle(),
                "deleting" => new DeletingSeaweedFSLifecycle(Now, Now),
                "purging" => new PurgingSeaweedFSLifecycle(Now, Now),
                _ => new DeletedSeaweedFSLifecycle(Now)
            }
        };
        var (operation, _, revision) = Assert.Single(await ConsumeAsync(scenario, Changed(scenario, 2)));
        Assert.Equal((expected, 9L), (operation, revision));
    }

    [Fact]
    public async Task A_missing_instance_is_removed_at_the_event_revision_and_a_late_create_does_not_revive_it()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        var created = Created(scenario);
        var changed = Changed(scenario, 5);
        scenario.Instance = scenario.Instance with { Lifecycle = new DeletedSeaweedFSLifecycle(Now) };
        Assert.Empty(await ConsumeAsync(scenario, created));

        scenario.Instance = scenario.Instance with { Id = Id() };
        Assert.Empty(await ConsumeAsync(scenario, created));
        var (operation, identity, revision) = Assert.Single(await ConsumeAsync(scenario, changed));
        Assert.Equal(("delete", 5L), (operation, revision));
        Assert.Equal(
            new SearchProjectionIdentity(
                changed.EventCore.TenantId,
                SeaweedFSResourceDeployment.ResourceType,
                changed.SeaweedFSId),
            identity);
    }

    private static SeaweedFSServiceCreatedEvent Created(SeaweedFSKubernetesScenario scenario) => new(
        scenario.Instance.Id,
        "stale-name",
        Id(),
        new("SingleNode", 1, Id()),
        [],
        1,
        EventCore.Create(scenario.Instance.TenantId));

    private static SeaweedFSServiceChangedEvent Changed(SeaweedFSKubernetesScenario scenario, long revision) => new(
        scenario.Instance.Id,
        "stale-name",
        Id(),
        revision,
        SeaweedFSChangeOperations.Updated,
        EventCore.Create(scenario.Instance.TenantId));

    private static async Task<List<(string Operation, object Value, long Revision)>> ConsumeAsync<T>(
        SeaweedFSKubernetesScenario scenario,
        T message)
        where T : class
    {
        var calls = new List<(string, object, long)>();

        Task Record(
            string operation,
            object value,
            long revision)
        {
            calls.Add((operation, value, revision));
            return Task.CompletedTask;
        }

        var consumer = new SeaweedFSSearchConsumer(
            scenario.LoadInstance,
            (snapshot, _) => Record("create", snapshot, snapshot.ResourceRevision),
            (snapshot, _) => Record("update", snapshot, snapshot.ResourceRevision),
            (
                identity, revision,
                _) => Record("delete", identity, revision));
        await ((IConsumer<T>)(object)consumer).Consume(TestConsumeContext.Create(message));
        return calls;
    }
}
