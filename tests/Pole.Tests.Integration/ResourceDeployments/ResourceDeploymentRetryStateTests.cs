// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

/// <summary>What a placement says about automatic retry while a deployment moves through its states.</summary>
public sealed class ResourceDeploymentRetryStateTests
{
    private static readonly DateTime CreatedAtUtc = new(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly string ClaimId = ObjectId.GenerateNewId().ToString();
    private DateTime now = CreatedAtUtc;

    [Fact]
    public void Failed_attempts_stay_visible_until_an_attempt_succeeds()
    {
        var pending = Pending();
        AssertRetry(pending, failedAttempts: 0);
        AssertRetry(Start(pending), failedAttempts: 0);

        var failed = Fail(Start(pending), retryable: true);
        AssertRetry(failed, failedAttempts: 1, retryAtUtc: now.AddMinutes(1));

        var waiting = failed.Retry(Next());
        AssertRetry(waiting, failedAttempts: 1);
        var running = Start(waiting);
        AssertRetry(running, failedAttempts: 1);
        AssertRetry(Fail(running, retryable: true), failedAttempts: 2, retryAtUtc: now.AddMinutes(1));
        AssertRetry(Complete(running), failedAttempts: 0);
    }

    [Fact]
    public void A_final_failure_has_no_time_and_cannot_be_retried()
    {
        var placement = AssertRetry(Fail(Start(Pending()), retryable: false), failedAttempts: 1);

        Assert.Equal(ResourceDeploymentStatus.Failed, placement.Status);
        Assert.False(placement.Retryable);
    }

    [Fact]
    public void A_failed_periodic_check_of_an_applied_deployment_leaves_nothing_behind_after_recovery()
    {
        var applied = Complete(Start(Pending()));

        var failed = Fail(Start(applied.RequestVerification(Next())), retryable: true);
        AssertRetry(failed, failedAttempts: 1, retryAtUtc: now.AddMinutes(1));

        var recovered = Complete(Start(failed.Retry(Next())));
        var placement = AssertRetry(recovered, failedAttempts: 0);
        Assert.Equal(ResourceDeploymentStatus.Applied, placement.Status);
        Assert.Null(placement.FailureCode);
        AssertRetry(recovered.RequestVerification(Next()), failedAttempts: 0);
    }

    [Fact]
    public void A_new_configuration_after_several_failures_starts_the_count_again()
    {
        var failed = Fail(Start(Pending()), retryable: true);
        for (var attempt = 2; attempt <= 6; attempt++)
            failed = Fail(Start(failed.Retry(Next())), retryable: true);
        AssertRetry(failed, failedAttempts: 6, retryAtUtc: now.AddMinutes(1));

        var changed = failed.RequestReconciliation(
            failed.ResolvedPlacement,
            runtimeCellReady: true,
            Next(),
            resourceRevision: 2,
            fixedReplicas: 1);

        Assert.Equal(2, changed.DesiredGeneration);
        AssertRetry(changed, failedAttempts: 0);
        AssertRetry(Fail(Start(changed), retryable: true), failedAttempts: 1, retryAtUtc: now.AddMinutes(1));
    }

    [Fact]
    public void A_failing_deletion_reports_its_attempts_while_its_status_stays_the_same()
    {
        var failed = Fail(Start(Complete(Start(Pending())).RequestDeletion(Next())), retryable: true);
        var waiting = failed.Retry(Next());

        Assert.Equal(
            ResourceDeploymentStatus.Deleting,
            AssertRetry(waiting, failedAttempts: 1).Status);
        Assert.Equal(
            ResourceDeploymentStatus.Deleting,
            AssertRetry(Start(waiting), failedAttempts: 1).Status);
    }

    private static PlacementSummaryDto AssertRetry(
        ResourceDeployment deployment,
        int failedAttempts,
        DateTime? retryAtUtc = null)
    {
        var placement = deployment.ToPlacementSummaryDto(
            new ResourceDeploymentIsolationDto("Unknown", "Ready", "Test", null));
        Assert.Equal(failedAttempts, placement.FailedAttempts);
        Assert.Equal(retryAtUtc is not null, placement.Retryable);
        Assert.Equal(retryAtUtc, placement.RetryNotBeforeUtc);
        return placement;
    }

    private DateTime Next() => now = now.AddMinutes(2);

    private ResourceDeployment Start(ResourceDeployment deployment) => deployment.Start(
        deployment.DesiredGeneration,
        deployment.DesiredOperation,
        ClaimId,
        Next(),
        now.AddMinutes(5));

    private ResourceDeployment Complete(ResourceDeployment deployment) => deployment.Complete(
        deployment.DesiredGeneration,
        deployment.DesiredOperation,
        ClaimId,
        [],
        Next());

    private ResourceDeployment Fail(ResourceDeployment deployment, bool retryable) => deployment.Fail(
        deployment.DesiredGeneration,
        deployment.DesiredOperation,
        ClaimId,
        "KubernetesUnavailable",
        "Kubernetes API is temporarily unavailable.",
        retryable,
        Next(),
        now.AddMinutes(1));

    private static ResourceDeployment Pending() => ResourceDeploymentFactory.Create(
            ObjectId.GenerateNewId().ToString(),
            ResourceTypeId.Create("pole/retry-test"),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ResolvedResourcePlacement.Create(
                ObjectId.GenerateNewId().ToString(),
                ObjectId.GenerateNewId().ToString(),
                "private-native-namespace",
                1,
                1,
                null,
                null,
                ResourceDeploymentTestData.Compute(),
                CreatedAtUtc),
            ResourcePlacementCapability.SingleTarget,
            true,
            ResourceDeploymentFactory.DefaultOptions with
            {
                Id = ObjectId.GenerateNewId().ToString(),
                CreatedAtUtc = CreatedAtUtc,
            });
}
