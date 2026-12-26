// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.DeploymentTargets.Application.Admission;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.DeploymentTargets;

[Collection(IntegrationTestCollection.Global)]
public sealed class DeploymentTargetRetainedWorkloadFenceTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_paused_target_returns_its_current_configuration_revision(bool acceptsWorkloads, bool attested)
    {
        var target = DeploymentTargetNetworkPolicyTests.Target();
        if (attested)
            target = target.AttestForTests();
        target = target with
        {
            AcceptsWorkloads = acceptsWorkloads,
            WorkloadConfiguration = target.WorkloadConfiguration with { Revision = 7 },
        };
        await DbContext.DeploymentTargets.InsertOneAsync(target);

        var outcome = await FenceAsync(target.Id);

        var fenced = Assert.IsType<DeploymentTargetRetainedWorkloadFenced>(outcome.Value);
        Assert.Equal(7, fenced.WorkloadConfigurationRevision);
        Assert.Equal(target.ReferenceFence + 1, (await LoadAsync(target.Id)).ReferenceFence);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_disabled_target_or_one_marked_for_deletion_is_rejected(bool enabled)
    {
        var target = DeploymentTargetNetworkPolicyTests.Target().AttestForTests() with
        {
            Enabled = enabled,
            AcceptsWorkloads = false,
            DeletionRequestedAtUtc = enabled ? DateTime.UtcNow : null,
        };
        await DbContext.DeploymentTargets.InsertOneAsync(target);

        var outcome = await FenceAsync(target.Id);

        Assert.Equal(
            target.Id,
            Assert.IsType<DeploymentTargetRetainedWorkloadRejected>(outcome.Value).DeploymentTargetId);
        Assert.Equal(target.ReferenceFence, (await LoadAsync(target.Id)).ReferenceFence);
    }

    private Task<FenceDeploymentTargetForRetainedWorkloadOutcome> FenceAsync(string targetId) =>
        new MongoRunTransaction(Fixture.Client)
            .InvokeOutcomeAsync<FenceDeploymentTargetForRetainedWorkloadOutcome>(async (transaction, ct) =>
                transaction.Commit(
                    await new MongoFenceDeploymentTargetForRetainedWorkload(DbContext.DeploymentTargets).InvokeAsync(
                        targetId,
                        transaction.Session,
                        ct)));

    private Task<DeploymentTarget> LoadAsync(string id) =>
        DbContext.DeploymentTargets.Find(target => target.Id == id).SingleAsync();
}
