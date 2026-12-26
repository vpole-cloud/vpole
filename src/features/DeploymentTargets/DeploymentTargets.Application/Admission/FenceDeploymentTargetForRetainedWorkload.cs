// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Application.Mongo;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;

namespace Pole.Features.DeploymentTargets.Application.Admission;

internal sealed class MongoFenceDeploymentTargetForRetainedWorkload(
    IMongoCollection<DeploymentTarget> deploymentTargets
)
{
    public async Task<FenceDeploymentTargetForRetainedWorkloadOutcome> InvokeAsync(
        string deploymentTargetId,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deploymentTargetId);
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsInTransaction)
            throw new InvalidOperationException(
                "A retained workload must fence its deployment target inside the MongoDB transaction of its owner.");

        var target = await deploymentTargets.FindOneAndUpdateAsync(
            session,
            DeploymentTargetFilters.FenceableForRetainedWorkload(deploymentTargetId),
            Builders<DeploymentTarget>.Update.Inc(target => target.ReferenceFence, 1),
            cancellationToken: cancellationToken);
        return target is null
            ? new DeploymentTargetRetainedWorkloadRejected(deploymentTargetId)
            : new DeploymentTargetRetainedWorkloadFenced(target.WorkloadConfiguration.Revision);
    }
}
