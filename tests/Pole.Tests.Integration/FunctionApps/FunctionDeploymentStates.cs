// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ResourceDeployments.Domain;

namespace Pole.Tests.Integration.FunctionApps;

/// <summary>Moves a stored deployment through the states that its reconciler produces.</summary>
internal static class FunctionDeploymentStates
{
    private const string ClaimId = "507f1f77bcf86cd799439055";

    public static ResourceDeployment Claimed(ResourceDeployment deployment)
    {
        var now = DateTime.UtcNow;
        return deployment.MarkRuntimeCellReady(now)
            .Start(
                deployment.DesiredGeneration,
                ResourceDeploymentOperation.Apply,
                ClaimId,
                now,
                now.AddMinutes(5));
    }

    public static ResourceDeployment Applied(ResourceDeployment deployment) => Claimed(deployment)
        .Complete(
            deployment.DesiredGeneration,
            ResourceDeploymentOperation.Apply,
            ClaimId,
            [],
            DateTime.UtcNow);

    public static ResourceDeployment Failed(ResourceDeployment deployment, bool retryable)
    {
        var claimed = Claimed(deployment);
        var now = DateTime.UtcNow;
        return claimed.Fail(
            deployment.DesiredGeneration,
            ResourceDeploymentOperation.Apply,
            ClaimId,
            "TestFailure",
            "The test deployment failed.",
            retryable,
            now,
            now);
    }
}
