// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using k8s.Models;
using Pole.Features.Postgres.Application.Kubernetes;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Features.Postgres.Tests;

/// <summary>
///     A cluster that cannot stop yet gets one short fence, which ends the sessions that were open before the deletion.
/// </summary>
public sealed partial class PostgresStopTests
{
    private const string Fence = "cnpg.io/fencedInstances";
    private const string FencedAt = "lifecycle.vpole.cloud/fenced-at";
    private const string FencedGeneration = "lifecycle.vpole.cloud/fenced-generation";
    private const string DefaultDeny = "pole-default-deny-ingress";
    private const string AllInstances = """["*"]""";

    private static readonly DateTimeOffset Now = new(NowUtc);

    [Fact]
    public async Task Fence_stands_for_a_minute_and_comes_once_for_each_stop()
    {
        await WaitForHealthyAsync(2);

        Assert.Equal(PostgresFenceOutcome.Fenced, await AdvanceAsync(2, Now));
        await AssertFencedAsync(2, Now);
        Assert.Equal(PostgresFenceOutcome.Unchanged, await AdvanceAsync(2, Now.AddSeconds(59)));
        await AssertFencedAsync(2, Now);

        Assert.Equal(PostgresFenceOutcome.Lifted, await AdvanceAsync(2, Now.AddSeconds(60)));
        await AssertNotFencedAsync();
        await AssertStoppedAsync(2);

        // The cluster is still unhealthy days later.
        Assert.Equal(PostgresFenceOutcome.Unchanged, await AdvanceAsync(2, Now.AddDays(3)));
        await AssertNotFencedAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Hibernated")]
    [InlineData("DeletingPods")]
    public async Task Cluster_that_can_stop_gets_no_fence(string? reason)
    {
        await WaitForHealthyAsync(2, reason);

        Assert.Equal(PostgresFenceOutcome.Unchanged, await AdvanceAsync(2, Now));

        await AssertNotFencedAsync();
    }

    [Fact]
    public async Task Only_the_stop_that_was_asked_for_gets_a_fence()
    {
        await WaitForHealthyAsync(2);
        Assert.Equal(PostgresFenceOutcome.Unchanged, await AdvanceAsync(3, Now));

        // Somebody started it in Kubernetes, or it belongs to another deployment.
        await AnnotateAsync(Hibernation, "off");
        Assert.Equal(PostgresFenceOutcome.Unchanged, await AdvanceAsync(2, Now));
        await AnnotateAsync(Hibernation, "on");
        await PatchAsync(new { metadata = new { labels = Pair("vpole.cloud/resource-deployment-id", "another") } });
        Assert.Equal(PostgresFenceOutcome.Unchanged, await AdvanceAsync(2, Now));

        await AssertNotFencedAsync();
    }

    [Theory]
    [InlineData("the port of PostgreSQL")]
    [InlineData("that port after another one")]
    [InlineData("no ports")]
    [InlineData("a port without a number")]
    [InlineData("a range")]
    [InlineData("a named port")]
    public async Task Open_network_delays_the_fence(string rule)
    {
        await WaitForHealthyAsync(2);
        api.Seed(
            Policy(
                "connection",
                rule switch
                {
                    "the port of PostgreSQL" => Rule(new V1NetworkPolicyPort { Port = 5432 }),
                    "that port after another one" => Rule(
                        new V1NetworkPolicyPort { Port = 9187 },
                        new V1NetworkPolicyPort { Port = 5432 }),
                    "no ports" => new V1NetworkPolicyIngressRule(),
                    "a port without a number" => Rule(new V1NetworkPolicyPort { Protocol = "TCP" }),
                    "a range" => Rule(new V1NetworkPolicyPort { Port = 5000, EndPort = 6000 }),
                    "a named port" => Rule(new V1NetworkPolicyPort { Port = "postgresql" }),
                    _ => throw new ArgumentOutOfRangeException(nameof(rule), rule, null),
                }));

        Assert.Equal(PostgresFenceOutcome.Unchanged, await AdvanceAsync(2, Now));
        await AssertNotFencedAsync();

        api.Delete<V1NetworkPolicy>(Namespace, "connection");
        Assert.Equal(PostgresFenceOutcome.Fenced, await AdvanceAsync(2, Now));
    }

    [Fact]
    public async Task Policy_with_a_selector_that_vPole_does_not_evaluate_counts_as_open_and_does_not_isolate()
    {
        await WaitForHealthyAsync(2);
        var expression = new V1LabelSelector
        {
            MatchExpressions = [new V1LabelSelectorRequirement { Key = "role", OperatorProperty = "Exists" }],
        };
        var unclear = Policy("unclear", Rule(new V1NetworkPolicyPort { Port = 5432 }));
        unclear.Spec.PodSelector = expression;
        api.Seed(unclear);
        Assert.Equal(PostgresFenceOutcome.Unchanged, await AdvanceAsync(2, Now));
        api.Delete<V1NetworkPolicy>(Namespace, "unclear");

        api.Modify<V1NetworkPolicy>(Namespace, DefaultDeny, policy => policy.Spec.PodSelector = expression);
        Assert.Equal(PostgresFenceOutcome.Unchanged, await AdvanceAsync(2, Now));

        await AssertNotFencedAsync();
    }

    [Fact]
    public async Task Pod_without_the_default_denial_counts_as_open()
    {
        await WaitForHealthyAsync(2);
        api.Delete<V1NetworkPolicy>(Namespace, DefaultDeny);

        Assert.Equal(PostgresFenceOutcome.Unchanged, await AdvanceAsync(2, Now));

        await AssertNotFencedAsync();
    }

    [Fact]
    public async Task Rules_for_other_ports_other_pods_and_the_cluster_itself_do_not_delay_the_fence()
    {
        await WaitForHealthyAsync(2);
        api.Seed(Policy("metrics", Rule(new V1NetworkPolicyPort { Port = 9187 })));
        var other = Policy("other", Rule(new V1NetworkPolicyPort { Port = 5432 }));
        other.Spec.PodSelector.MatchLabels = Pair("vpole.cloud/resource-deployment-id", "another");
        api.Seed(other);
        foreach (var purpose in new[] { "postgres-replication", "postgres-operator" })
        {
            var own = Policy(purpose, Rule(new V1NetworkPolicyPort { Port = 5432 }));
            own.Metadata.Labels = new Dictionary<string, string>
            {
                ["vpole.cloud/resource-deployment-id"] = DeploymentId,
                ["vpole.cloud/policy-purpose"] = purpose,
            };
            api.Seed(own);
        }

        Assert.Equal(PostgresFenceOutcome.Fenced, await AdvanceAsync(2, Now));
    }

    [Theory]
    [InlineData(AllInstances)]
    [InlineData("""["cluster-1"]""")]
    public async Task Fence_of_somebody_else_stays_also_after_a_restore(string fence)
    {
        await WaitForHealthyAsync(2);
        await AnnotateAsync(Fence, fence);

        Assert.Equal(PostgresFenceOutcome.Unchanged, await AdvanceAsync(2, Now));
        Assert.Equal(fence, await AnnotationAsync(Fence));
        Assert.Null(await AnnotationAsync(FencedAt));

        await ApplyAsync(3, Active);
        await AssertRunningAsync(3);
        Assert.Equal(fence, await AnnotationAsync(Fence));
    }

    /// <summary>After that, the same value from somebody else must not look like the fence of vPole.</summary>
    [Fact]
    public async Task Fence_that_somebody_replaced_is_no_longer_the_one_of_vPole()
    {
        await WaitForHealthyAsync(2);
        await AdvanceAsync(2, Now);
        await AnnotateAsync(Fence, """["cluster-1"]""");

        Assert.Equal(PostgresFenceOutcome.Lifted, await AdvanceAsync(2, Now.AddSeconds(1)));

        Assert.Equal("""["cluster-1"]""", await AnnotationAsync(Fence));
        Assert.Null(await AnnotationAsync(FencedAt));
        await AnnotateAsync(Fence, AllInstances);
        Assert.Equal(PostgresFenceOutcome.Unchanged, await AdvanceAsync(2, Now.AddDays(1)));
        Assert.Equal(AllInstances, await AnnotationAsync(Fence));
    }

    [Theory]
    [InlineData("yesterday")]
    [InlineData("")]
    [InlineData("2027-06-01T00:00:00.0000000+00:00")]
    public async Task Fence_with_a_damaged_date_is_lifted_at_once(string fencedAt)
    {
        await WaitForHealthyAsync(2);
        await AdvanceAsync(2, Now);
        await AnnotateAsync(FencedAt, fencedAt);

        Assert.Equal(PostgresFenceOutcome.Lifted, await AdvanceAsync(2, Now.AddSeconds(1)));

        await AssertNotFencedAsync();
    }

    [Fact]
    public async Task Restore_lifts_the_fence_and_a_new_deletion_gets_its_own()
    {
        await WaitForHealthyAsync(2);
        await AdvanceAsync(2, Now);

        await ApplyAsync(3, Active);

        await AssertRunningAsync(3);
        await AssertNotFencedAsync();
        Assert.Null(await AnnotationAsync(FencedGeneration));

        await ApplyAsync(4, Deleted);
        SetStopReason("WaitingForHealthy");
        Assert.Equal(PostgresFenceOutcome.Fenced, await AdvanceAsync(4, Now.AddHours(1)));
        await AssertFencedAsync(4, Now.AddHours(1));
    }

    /// <summary>The decision has read the stopped cluster before the restore, and writes after it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fence_and_lifting_that_a_restore_overtakes_change_nothing(bool lifting)
    {
        await WaitForHealthyAsync(2);
        if (lifting)
            await AdvanceAsync(2, Now);
        var gate = api.Gate(request => request.Is("patch", "clusters", Name));
        var late = AdvanceAsync(2, Now.AddMinutes(2));
        await gate.Reached;
        await ApplyAsync(3, Active);
        // Somebody fences the restored cluster. The late lifting must not end that either.
        if (lifting)
            await AnnotateAsync(Fence, AllInstances);
        gate.Release();

        Assert.Equal(PostgresFenceOutcome.Unchanged, await late);

        await AssertRunningAsync(3);
        Assert.Equal(lifting ? AllInstances : null, await AnnotationAsync(Fence));
        Assert.Null(await AnnotationAsync(FencedAt));
    }

    [Fact]
    public async Task Late_apply_does_not_lift_the_fence()
    {
        await ApplyAsync(1, Active);
        await WaitForHealthyAsync(4);
        await AdvanceAsync(4, Now);

        Assert.Equal(
            "PostgresStoppedLater",
            Assert.IsType<Pole.Features.ResourceDeployments.Contracts.ResourceDeploymentAdapterResult.Failed>(
                    await ApplyAsync(3, Active))
                .FailureCode);

        await AssertFencedAsync(4, Now);
    }

    [Fact]
    public async Task Fence_waits_out_the_writes_of_the_operator()
    {
        await WaitForHealthyAsync(2);
        api.Fail(request => request.Is("patch", "clusters", Name), HttpStatusCode.Conflict);
        Assert.Equal(PostgresFenceOutcome.Fenced, await AdvanceAsync(2, Now));

        api.Fail(request => request.Is("patch", "clusters", Name), HttpStatusCode.Conflict);
        Assert.Equal(PostgresFenceOutcome.Lifted, await AdvanceAsync(2, Now.AddMinutes(1)));

        await AssertNotFencedAsync();
    }

    [Fact]
    public async Task Missing_cluster_needs_no_fence() => Assert.Equal(
        PostgresFenceOutcome.Unchanged,
        await AdvanceAsync(2, Now));

    /// <summary>The cluster is stopped, its network is closed, and the operator says what it waits for.</summary>
    private async Task WaitForHealthyAsync(long generation, string? reason = "WaitingForHealthy")
    {
        if (await ClusterAsync() is null)
            await ApplyAsync(1, Active);
        await ApplyAsync(generation, Deleted);
        api.Seed(
            new V1Pod
            {
                Metadata = new V1ObjectMeta
                {
                    Name = $"{Name}-1",
                    NamespaceProperty = Namespace,
                    Labels = Pair("vpole.cloud/resource-deployment-id", DeploymentId),
                },
                Spec = new V1PodSpec { Containers = [new V1Container { Name = "postgres", Image = "postgres" }] },
            });
        var denial = Policy(DefaultDeny);
        denial.Spec.PodSelector = new V1LabelSelector();
        api.Seed(denial);
        SetStopReason(reason);
    }

    private void SetStopReason(string? reason) => api.Modify(
        "postgresql.cnpg.io/v1",
        "clusters",
        Namespace,
        Name,
        cluster => cluster["status"] = new JsonObject
        {
            ["conditions"] = reason is null
                ? new JsonArray()
                : new JsonArray(
                    new JsonObject { ["type"] = "Ready", ["reason"] = "ClusterIsNotReady" },
                    new JsonObject { ["type"] = Hibernation, ["status"] = "False", ["reason"] = reason }),
        });

    private static V1NetworkPolicy Policy(string name, params V1NetworkPolicyIngressRule[] rules) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = Namespace },
        Spec = new V1NetworkPolicySpec
        {
            PolicyTypes = ["Ingress"],
            PodSelector
                = new V1LabelSelector { MatchLabels = Pair("vpole.cloud/resource-deployment-id", DeploymentId) },
            Ingress = rules,
        },
    };

    private static V1NetworkPolicyIngressRule Rule(params V1NetworkPolicyPort[] ports) => new() { Ports = ports };

    private Task<PostgresFenceOutcome> AdvanceAsync(long generation, DateTimeOffset now) => PostgresStopFence.advance(
        client,
        new PostgresClusterStop(Active.Id, Namespace, DeploymentId, generation),
        now,
        1,
        CancellationToken.None);

    private async Task AssertFencedAsync(long generation, DateTimeOffset since)
    {
        Assert.Equal(AllInstances, await AnnotationAsync(Fence));
        Assert.Equal(since.ToString("O", CultureInfo.InvariantCulture), await AnnotationAsync(FencedAt));
        Assert.Equal(generation.ToString(CultureInfo.InvariantCulture), await AnnotationAsync(FencedGeneration));
        await AssertStoppedAsync(generation);
    }

    private async Task AssertNotFencedAsync()
    {
        Assert.Null(await AnnotationAsync(Fence));
        Assert.Null(await AnnotationAsync(FencedAt));
    }
}
