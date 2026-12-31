// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Kubernetes;
using Xunit;

namespace Pole.Features.Functions.Tests;

/// <summary>
///     The scaler with the real coordinator, which every call passes. The calls are shorter than the time between two
///     looks of the scaler, so no look sees one of them running.
/// </summary>
public sealed partial class FunctionScalerTests
{
    private const int DelaySeconds = 20;
    private static readonly TimeSpan BetweenLooks = TimeSpan.FromSeconds(2);

    [Theory]
    [InlineData(FunctionAdmissionTriggerKind.Http, 0, 1)]
    [InlineData(FunctionAdmissionTriggerKind.Timer, 0, 1)]
    [InlineData(FunctionAdmissionTriggerKind.Http, 1, 3)]
    public async Task Revision_with_calls_between_two_looks_is_stopped_only_after_the_last_call(
        FunctionAdmissionTriggerKind trigger,
        int minInstances,
        int pods)
    {
        await using var used = await StartUsedRevisionAsync(minInstances, pods);

        for (var elapsed = TimeSpan.Zero; elapsed < TimeSpan.FromSeconds(4 * DelaySeconds); elapsed += BetweenLooks)
        {
            await used.LookAsync();
            Assert.Empty(used.Scaled);
            used.Time.Advance(BetweenLooks / 2);
            await used.CallAsync(trigger);
            used.Time.Advance(BetweenLooks / 2);
        }

        used.Time.Advance(TimeSpan.FromSeconds(DelaySeconds - 2));
        await used.LookAsync();
        Assert.Empty(used.Scaled);

        used.Time.Advance(TimeSpan.FromSeconds(1));
        await used.LookAsync();
        Assert.Equal([minInstances], used.Scaled);
    }

    [Fact]
    public async Task Call_that_never_ends_counts_until_its_lease_expires()
    {
        await using var used = await StartUsedRevisionAsync();
        await used.LookAsync();
        var lease = await used.BeginCallAsync();

        // The server of the call is gone. The scaler looks again only after the lease.
        used.Time.Advance(lease.ExpiresAtUtc - Now + TimeSpan.FromSeconds(DelaySeconds - 1));
        await used.LookAsync();
        Assert.Empty(used.Scaled);

        used.Time.Advance(TimeSpan.FromSeconds(1));
        await used.LookAsync();
        Assert.Equal([0], used.Scaled);
    }

    [Fact]
    public async Task New_revision_without_calls_is_stopped_after_its_own_delay()
    {
        await using var used = await StartUsedRevisionAsync(recoveryGraceSeconds: 300);
        await used.LookAsync();

        used.Time.Advance(TimeSpan.FromSeconds(DelaySeconds - 1));
        await used.LookAsync();
        Assert.Empty(used.Scaled);

        used.Time.Advance(TimeSpan.FromSeconds(1));
        await used.LookAsync();
        Assert.Equal([0], used.Scaled);
    }

    [Theory]
    [InlineData(0, DelaySeconds)]
    [InlineData(300, 300)]
    public async Task Coordinator_that_was_loaded_again_delays_the_stop_and_does_not_prevent_it(
        int recoveryGraceSeconds,
        int stoppedAfterSeconds)
    {
        await using var used = await StartUsedRevisionAsync(recoveryGraceSeconds: recoveryGraceSeconds);
        await used.CallAsync();
        await used.LookAsync();
        used.Time.Advance(TimeSpan.FromSeconds(DelaySeconds - 1));
        await used.LookAsync();

        // The time of the last call is lost here.
        await used.ReloadCoordinatorAsync();
        await used.LookAsync();
        await used.LookAsync();
        used.Time.Advance(TimeSpan.FromSeconds(stoppedAfterSeconds - 1));
        await used.LookAsync();
        await used.LookAsync();
        Assert.Empty(used.Scaled);

        used.Time.Advance(TimeSpan.FromSeconds(1));
        await used.LookAsync();
        await used.LookAsync();
        Assert.Equal([0], used.Scaled);
    }

    [Fact]
    public async Task Call_between_the_look_and_the_decision_prevents_the_stop()
    {
        await using var used = await StartUsedRevisionAsync();
        await used.CallAsync();
        var ownership = await used.Coordinator.TryAcquireOwnershipAsync(
            used.Key,
            new FunctionScalerOwnershipRequest("scaler", "server"));
        var token = Assert.IsType<FunctionScalerOwnershipToken>(ownership.Token);

        used.Time.Advance(TimeSpan.FromSeconds(3));
        var tooEarly = await BeginAsync(TimeSpan.FromSeconds(4));
        var idleLongEnough = await BeginAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(FunctionQuiescingDecisionKind.RecentlyUsed, tooEarly.Kind);
        Assert.Equal(1000, tooEarly.RetryAfterMilliseconds);
        Assert.Equal(FunctionQuiescingDecisionKind.Granted, idleLongEnough.Kind);

        Task<FunctionQuiescingDecision> BeginAsync(TimeSpan minimumIdle) => used.Coordinator.BeginQuiescingAsync(
            used.Key,
            new FunctionQuiescingBeginRequest("stop", token, 0, 1, minimumIdle, IsServing: true));
    }

    [Fact]
    public async Task Recent_call_does_not_keep_a_replaced_revision_after_its_drain_limit()
    {
        await using var used = await StartUsedRevisionAsync(
            status: new DrainingFunctionRevisionStatus(Now.AddHours(-2), Now.AddHours(-1)));
        await used.CallAsync();

        await used.LookAsync();

        Assert.Equal([0], used.Scaled);
    }

    private static async Task<UsedRevision> StartUsedRevisionAsync(
        int minInstances = 0,
        int pods = 1,
        int recoveryGraceSeconds = 0,
        FunctionRevisionStatus? status = null)
    {
        var time = new MutableTimeProvider(Now);
        var silo = new FunctionCoordinatorSilo(new ClockOf(time), recoveryGraceSeconds);
        await silo.InitializeAsync();
        var harness = CreateHarness(
            new FunctionScalingPolicy(minInstances, 5, 4, 8, DelaySeconds, 30),
            new FunctionReplicaState(pods, pods, pods, pods),
            status: status,
            isServing: status is null,
            endpoints: Enumerable.Range(1, pods).Select(pod => Endpoint($"pod-{pod}")).ToArray(),
            time: time,
            realCoordinator: silo.Client);
        return new UsedRevision(silo, harness);
    }

    /// <summary>Only the time of day. Timers of the scaler stay with the original.</summary>
    private sealed class ClockOf(
        TimeProvider original
    ) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => original.GetUtcNow();
    }

    private sealed class UsedRevision(
        FunctionCoordinatorSilo silo,
        Harness harness
    ) : IAsyncDisposable
    {
        public MutableTimeProvider Time => harness.Time;
        public IReadOnlyList<int> Scaled => harness.Kubernetes.ScaleRequests;
        public FunctionCoordinationClient Coordinator => silo.Client;

        public FunctionRevisionCoordinationKey Key { get; } = new(
            harness.Target.App.TenantId,
            harness.Target.App.Id,
            harness.Target.Revision.Id);

        public async ValueTask DisposeAsync() => await silo.DisposeAsync();

        public Task LookAsync() => harness.Scaler.RunOnceAsync(CancellationToken.None);

        public Task ReloadCoordinatorAsync() => silo.ReloadAsync(Key);

        public async Task CallAsync(FunctionAdmissionTriggerKind trigger = FunctionAdmissionTriggerKind.Http)
        {
            var token = await BeginCallAsync(trigger);
            Assert.Equal(
                FunctionAdmissionReleaseDecision.Released,
                await silo.Client.ReleaseAsync(
                    Key,
                    new FunctionAdmissionReleaseRequest(
                        token.AdmissionId,
                        token.LeaseId,
                        token.CoordinatorIncarnation)));
        }

        public async Task<FunctionAdmissionToken> BeginCallAsync(
            FunctionAdmissionTriggerKind trigger = FunctionAdmissionTriggerKind.Http)
        {
            var id = Guid.NewGuid().ToString("N");
            var decision = await silo.Client.AcquireAsync(
                Key,
                new FunctionAdmissionRequest(id, id, "webhook", trigger, 0));
            return Assert.IsType<FunctionAdmissionToken>(decision.Token);
        }
    }
}
