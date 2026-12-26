// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceGroups.Application.Common;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.ResultType;
using Pole.Testing.Kubernetes;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ResourceGroups;

/// <summary>A verification keeps the cell serving until its failure is confirmed.</summary>
[Collection(IntegrationTestCollection.Global)]
public sealed class RuntimeCellVerificationAttemptTests(
    MongoReplicaSetFixture fixture
) : RuntimeCellLifecycleTestBase(fixture, true), IIsolatedIntegrationTest
{
    private static readonly DateTime VerifiedAt = InitialTime.AddMinutes(7);

    [Fact]
    public async Task Verification_keeps_the_generation_and_the_cell_serving()
    {
        var cell = await VerifyingCellAsync();

        Assert.IsType<VerifyingRuntimeCellState>(cell.State);
        Assert.Equal((1, 1), (cell.DesiredGeneration, cell.ObservedGeneration));
        Assert.Equal(ResourcePlacementState.Ready, cell.ToPlacement().State);
        Assert.Equal("ready", cell.ToDto().State);
        Assert.IsType<RuntimeCellIngressBaselineReady>(await BaselineAsync(cell));

        await AttemptAsync(cell, VerifiedAt.AddSeconds(1), Unit.Value);

        var verified = await CellAsync(cell.Id);
        Assert.IsType<ReadyRuntimeCellState>(verified.State);
        Assert.Equal((1, 1), (verified.DesiredGeneration, verified.ObservedGeneration));
        Assert.Equal(VerifiedAt.AddSeconds(1), verified.UpdatedAtUtc);
        Assert.Equal(2L, await CountAsync("runtime-cell-ready"));
    }

    [Fact]
    public async Task Third_failure_in_a_row_stops_the_cell_after_30_and_60_seconds()
    {
        // Earlier healthy verifications must not make the first retry wait longer.
        var cell = await VerifyingCellAsync();
        var now = VerifiedAt;
        for (var i = 0; i < 6; i++)
        {
            await AttemptAsync(cell, now, Unit.Value);
            now = now.AddMinutes(6);
            await CreateRecoveryJob(now).RecoverAsync();
            cell = await CellAsync(cell.Id);
        }

        var unavailable = new RuntimeCellNetworkPolicyUnavailable(cell.KubernetesNamespace);
        foreach (var (failures, delay) in new[] { (1, 30), (2, 60) })
        {
            await AttemptAsync(cell, now, unavailable);
            cell = await CellAsync(cell.Id);
            var verifying = Assert.IsType<VerifyingRuntimeCellState>(cell.State);
            Assert.Equal(failures, cell.ConsecutiveFailures);
            Assert.Equal(now.AddSeconds(delay), verifying.NextCheckAtUtc);
            Assert.Equal(ResourcePlacementState.Ready, cell.ToPlacement().State);
            Assert.IsType<RuntimeCellIngressBaselineReady>(await BaselineAsync(cell));
            var dto = cell.ToDto();
            Assert.Equal(
                ("ready", "NetworkPolicyApplyFailed", verifying.NextCheckAtUtc),
                (dto.State, dto.FailureCode, dto.RetryNotBeforeUtc));
            var key = RuntimeCellPendingKey.Verification(cell.Id, cell.DesiredGeneration, failures);
            Assert.Equal(1L, await DbContext.OutboxMessages.CountDocumentsAsync(message => message.PendingKey == key));

            // The retry does nothing before its time.
            await AttemptAsync(cell, now.AddSeconds(delay - 1), Unit.Value);
            Assert.Equal(cell, await CellAsync(cell.Id));
            now = now.AddSeconds(delay);
        }

        Assert.Equal(0L, await CountAsync("runtime-cell-reconciliation-failed"));
        await AttemptAsync(cell, now, unavailable);

        cell = await CellAsync(cell.Id);
        var failed = Assert.IsType<FailedRuntimeCellState>(cell.State);
        Assert.Equal(now.AddMinutes(2), failed.RetryNotBeforeUtc);
        Assert.Equal(ResourcePlacementState.Failed, cell.ToPlacement().State);
        Assert.Equal("failed", cell.ToDto().State);
        Assert.IsType<RuntimeCellIngressBaselineNotReady>(await BaselineAsync(cell));
        Assert.Equal(1L, await CountAsync("runtime-cell-reconciliation-failed"));

        // As before, the retry of a failed cell is a new generation, which blocks until it succeeds.
        await CreateRecoveryJob(now.AddMinutes(2)).RecoverAsync();
        cell = await CellAsync(cell.Id);
        Assert.IsType<ProvisioningRuntimeCellState>(cell.State);
        Assert.Equal(2, cell.DesiredGeneration);
        Assert.IsType<RuntimeCellIngressBaselineNotReady>(await BaselineAsync(cell));
        await AttemptAsync(cell, now.AddMinutes(2), Unit.Value);
        cell = await CellAsync(cell.Id);
        Assert.Equal(0, cell.ConsecutiveFailures);
        Assert.True(cell.ServesObservedGeneration);
    }

    [Fact]
    public async Task Success_between_failures_resets_the_count()
    {
        var cell = await VerifyingCellAsync();
        var now = VerifiedAt;
        for (var i = 0; i < 2; i++)
        {
            await AttemptAsync(cell, now, new RuntimeCellNamespaceUnavailable(cell.KubernetesNamespace));
            cell = await CellAsync(cell.Id);
            now = now.AddSeconds(60);
        }

        await AttemptAsync(cell, now, Unit.Value);
        Assert.Equal(0, (await CellAsync(cell.Id)).ConsecutiveFailures);

        now = now.AddMinutes(6);
        await CreateRecoveryJob(now).RecoverAsync();
        await AttemptAsync(
            await CellAsync(cell.Id),
            now,
            new RuntimeCellNamespaceUnavailable(cell.KubernetesNamespace));

        cell = await CellAsync(cell.Id);
        Assert.Equal(1, cell.ConsecutiveFailures);
        Assert.True(cell.ServesObservedGeneration);
    }

    public static TheoryData<string, bool> Failures =>
        new()
        {
            { "namespace-conflict", true },
            { "policy-conflict", true },
            { nameof(DeploymentTargetUnavailableReason.NotFound), true },
            { nameof(DeploymentTargetUnavailableReason.Disabled), true },
            { nameof(DeploymentTargetUnavailableReason.DefaultNotConfigured), false },
            { nameof(DeploymentTargetUnavailableReason.ConnectionUnavailable), false },
            { "namespace-unavailable", false },
            { "policy-unavailable", false },
        };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Clear_answer_stops_the_cell_at_once(string failure, bool stops)
    {
        var cell = await VerifyingCellAsync();
        var name = cell.KubernetesNamespace;

        await AttemptAsync(
            cell,
            VerifiedAt,
            failure switch
            {
                "namespace-conflict" => new RuntimeCellNamespaceOwnershipConflict(name),
                "policy-conflict" => new RuntimeCellNetworkPolicyOwnershipConflict(name),
                "namespace-unavailable" => new RuntimeCellNamespaceUnavailable(name),
                "policy-unavailable" => new RuntimeCellNetworkPolicyUnavailable(name),
                _ => new RuntimeCellDeploymentTargetUnavailable(
                    name,
                    Enum.Parse<DeploymentTargetUnavailableReason>(failure)),
            });

        cell = await CellAsync(cell.Id);
        Assert.Equal(stops, cell.State is FailedRuntimeCellState);
        Assert.Equal(!stops, cell.ServesObservedGeneration);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unreachable_api_is_a_failed_attempt(bool verifying)
    {
        var cell = verifying ? await VerifyingCellAsync() : await InsertCellAsync();
        var api = new FakeKubernetesApi();
        api.Disconnect();
        using var client = api.CreateClient();
        var manager = new KubernetesRuntimeCellNamespaceManager(new FixedKubernetesClientProvider(client));

        await CreateReconciliationProgress(VerifiedAt, manager.EnsureCreatedAsync)
            .HandleAsync(ReconciliationEvent(cell));

        cell = await CellAsync(cell.Id);
        Assert.Equal(1, cell.ConsecutiveFailures);
        Assert.Equal(verifying, cell.ServesObservedGeneration);
        Assert.Equal(verifying, cell.State is VerifyingRuntimeCellState);
    }

    [Fact]
    public async Task Answer_that_is_not_json_is_a_failed_attempt()
    {
        var cell = await VerifyingCellAsync();
        var api = new FakeKubernetesApi();
        api.Respond(_ => true, HttpStatusCode.OK, "<html></html>");
        using var client = api.CreateClient();
        var manager = new KubernetesRuntimeCellNamespaceManager(new FixedKubernetesClientProvider(client));

        await CreateReconciliationProgress(VerifiedAt, manager.EnsureCreatedAsync)
            .HandleAsync(ReconciliationEvent(cell));

        await AssertOneFailedAttemptAsync(cell);
    }

    [Fact]
    public async Task Broken_answer_is_a_failed_attempt()
    {
        var cell = await VerifyingCellAsync();

        await CreateReconciliationProgress(
                VerifiedAt,
                (_, _) => throw new HttpIOException(HttpRequestError.ResponseEnded))
            .HandleAsync(ReconciliationEvent(cell));

        await AssertOneFailedAttemptAsync(cell);
    }

    [Fact]
    public async Task Unfinished_check_is_a_failed_attempt()
    {
        var cell = await VerifyingCellAsync();

        await CreateReconciliationProgress(
                VerifiedAt,
                async (_, ct) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return Unit.Value;
                },
                TimeSpan.FromMilliseconds(100))
            .HandleAsync(ReconciliationEvent(cell))
            .WaitAsync(TimeSpan.FromSeconds(20));

        await AssertOneFailedAttemptAsync(cell);
    }

    private async Task AssertOneFailedAttemptAsync(RuntimeCell cell)
    {
        cell = await CellAsync(cell.Id);
        Assert.Equal(1, cell.ConsecutiveFailures);
        Assert.True(cell.ServesObservedGeneration);
    }

    [Fact]
    public async Task Late_success_does_not_settle_the_next_verification()
    {
        var cell = await VerifyingCellAsync();

        // Both verifications have the same generation and no failures, so only their time tells them apart.
        await CreateReconciliationProgress(
                VerifiedAt.AddMinutes(8),
                async (_, _) =>
                {
                    await AttemptAsync(cell, VerifiedAt, Unit.Value);
                    await CreateRecoveryJob(VerifiedAt.AddMinutes(6)).RecoverAsync();
                    return Unit.Value;
                })
            .HandleAsync(ReconciliationEvent(cell));

        var next = Assert.IsType<VerifyingRuntimeCellState>((await CellAsync(cell.Id)).State);
        Assert.Equal(VerifiedAt.AddMinutes(6), next.RequestedAtUtc);
    }

    [Fact]
    public async Task Timeout_is_a_failed_attempt_but_a_shutdown_is_not()
    {
        var cell = await VerifyingCellAsync();
        using var shutdown = new CancellationTokenSource();
        var stopped = CreateReconciliationProgress(
            VerifiedAt,
            async (_, ct) =>
            {
                await shutdown.CancelAsync();
                ct.ThrowIfCancellationRequested();
                return Unit.Value;
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped.HandleAsync(
            ReconciliationEvent(cell),
            shutdown.Token));
        Assert.Equal(cell, await CellAsync(cell.Id));

        await CreateReconciliationProgress(VerifiedAt, (_, _) => throw new TaskCanceledException())
            .HandleAsync(ReconciliationEvent(cell));
        Assert.Equal(1, (await CellAsync(cell.Id)).ConsecutiveFailures);
    }

    [Fact]
    public async Task Late_result_of_an_older_attempt_is_ignored()
    {
        var cell = await VerifyingCellAsync();
        var unavailable = new RuntimeCellNamespaceUnavailable(cell.KubernetesNamespace);
        // The slow first run ends after a second run of the same attempt was recorded.
        await CreateReconciliationProgress(
                VerifiedAt,
                async (_, _) =>
                {
                    await AttemptAsync(cell, VerifiedAt, unavailable);
                    return unavailable;
                })
            .HandleAsync(ReconciliationEvent(cell));
        var retry = await CellAsync(cell.Id);
        Assert.Equal(1, retry.ConsecutiveFailures);

        // A repeated event of the first attempt does not run the retry early or again.
        await CreateReconciliationProgress(
                VerifiedAt.AddMinutes(1),
                (_, _) => throw new InvalidOperationException("The attempt is over."))
            .HandleAsync(ReconciliationEvent(cell));

        // A result of this verification must not settle the next one, which has the same generation.
        await CreateReconciliationProgress(
                VerifiedAt.AddMinutes(1),
                async (_, _) =>
                {
                    await AttemptAsync(retry, VerifiedAt.AddMinutes(1), Unit.Value);
                    await CreateRecoveryJob(VerifiedAt.AddMinutes(7)).RecoverAsync();
                    return new RuntimeCellNamespaceOwnershipConflict(cell.KubernetesNamespace);
                })
            .HandleAsync(ReconciliationEvent(retry));
        var next = await CellAsync(cell.Id);
        Assert.IsType<VerifyingRuntimeCellState>(next.State);
        Assert.Equal(0, next.ConsecutiveFailures);
    }

    [Fact]
    public async Task Deletion_wins_over_a_running_verification()
    {
        var cell = await VerifyingCellAsync();

        await CreateReconciliationProgress(
                VerifiedAt.AddSeconds(2),
                async (_, _) =>
                {
                    await DbContext.RuntimeCells.ReplaceOneAsync(
                        item => item.Id == cell.Id,
                        cell.RequestDeletion(VerifiedAt.AddSeconds(1)));
                    return Unit.Value;
                })
            .HandleAsync(ReconciliationEvent(cell));

        cell = await CellAsync(cell.Id);
        Assert.IsType<DeletingRuntimeCellState>(cell.State);
        Assert.False(cell.ServesObservedGeneration);
        Assert.Equal(ResourcePlacementState.Deleting, cell.ToPlacement().State);
    }

    [Fact]
    public async Task Recovery_repeats_only_an_overdue_attempt()
    {
        var cell = await VerifyingCellAsync();
        await AttemptAsync(cell, VerifiedAt, new RuntimeCellNamespaceUnavailable(cell.KubernetesNamespace));
        var key = RuntimeCellPendingKey.Verification(cell.Id, 1, 1);
        await DbContext.OutboxMessages.DeleteManyAsync(message => message.PendingKey == key);

        await CreateRecoveryJob(VerifiedAt.AddSeconds(59)).RecoverAsync();
        Assert.Equal(0L, await CountAsync());

        await CreateRecoveryJob(VerifiedAt.AddSeconds(60)).RecoverAsync();
        Assert.Equal(1L, await CountAsync());

        Task<long> CountAsync() => DbContext.OutboxMessages.CountDocumentsAsync(message => message.PendingKey == key);
    }

    [Fact]
    public async Task Provisioning_and_deletion_delays_count_failures_and_start_again_after_a_success()
    {
        var cell = await InsertCellAsync();
        var now = InitialTime;
        var delays = new List<TimeSpan>();
        for (var i = 0; i < 7; i++)
        {
            await AttemptAsync(cell, now, new RuntimeCellNamespaceUnavailable(cell.KubernetesNamespace));
            var failed = Assert.IsType<FailedRuntimeCellState>((await CellAsync(cell.Id)).State);
            delays.Add(failed.RetryNotBeforeUtc - now);
            now = failed.RetryNotBeforeUtc;
            await CreateRecoveryJob(now).RecoverAsync();
            cell = await CellAsync(cell.Id);
        }

        Assert.Equal([30, 60, 120, 240, 480, 900, 900], delays.Select(delay => (int)delay.TotalSeconds));
        await AttemptAsync(cell, now, Unit.Value);

        cell = (await CellAsync(cell.Id)).RequestDeletion(now.AddSeconds(1));
        await DbContext.RuntimeCells.ReplaceOneAsync(item => item.Id == cell.Id, cell);
        await CreateLifecyclePersistence(now.AddSeconds(2))
            .PersistDeletionAsync(
                cell,
                cell.DesiredGeneration,
                new RuntimeCellNamespaceUnavailable(cell.KubernetesNamespace));
        var deletion = Assert.IsType<FailedRuntimeCellState>((await CellAsync(cell.Id)).State);
        Assert.Equal(TimeSpan.FromSeconds(30), deletion.RetryNotBeforeUtc - deletion.AttemptedAtUtc);
    }

    private async Task<RuntimeCell> VerifyingCellAsync()
    {
        var cell = await InsertCellAsync();
        await AttemptAsync(cell, InitialTime.AddMinutes(1), Unit.Value);
        await CreateRecoveryJob(VerifiedAt).RecoverAsync();
        return await CellAsync(cell.Id);
    }

    private Task AttemptAsync(
        RuntimeCell cell,
        DateTime now,
        RuntimeCellEnsureOutcome outcome) => CreateReconciliationProgress(now, (_, _) => Task.FromResult(outcome))
        .HandleAsync(ReconciliationEvent(cell));

    private async Task<object?> BaselineAsync(RuntimeCell cell) =>
        (await new KubernetesEnsureRuntimeCellIngressBaseline(
            CreateLifecyclePersistence(VerifiedAt),
            (_, _) => Task.FromResult<RuntimeCellEnsureOutcome>(Unit.Value)).InvokeAsync(
            cell.TenantId,
            cell.Id,
            cell.DeploymentTargetId,
            cell.KubernetesNamespace)).Value;

    private Task<RuntimeCell> CellAsync(string id) => DbContext.RuntimeCells.Find(cell => cell.Id == id).SingleAsync();

    private Task<long> CountAsync(string name) =>
        DbContext.CountAllOutboxMessagesAsync($"pole.resource-groups/v1/{name}");
}
