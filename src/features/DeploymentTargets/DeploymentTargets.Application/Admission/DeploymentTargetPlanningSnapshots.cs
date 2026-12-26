// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Mongo;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;

namespace Pole.Features.DeploymentTargets.Application.Admission;

internal sealed class MongoDeploymentTargetPlanningSnapshots(
    IMongoCollection<DeploymentTarget> targets,
    FenceDeploymentTargetWorkloadConfigurations fence
)
{
    public async Task<ResolveDeploymentTargetPlanningSnapshotOutcome> ReadAsync(
        DeploymentTargetPlanningRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        RequireTransaction(session);
        var id = DeploymentTargetAdmissionSupport.NormalizeDeploymentTargetId(request.DeploymentTargetId);
        var target = await targets.Find(session, DeploymentTargetFilters.ById(id)).FirstOrDefaultAsync(ct);
        if (target is null)
            return new DeploymentTargetPlanningUnavailable(
                new DeploymentTargetWorkloadAdmissionError(new DeploymentTargetNotFound(id)));

        if (!request.AlreadyRuns &&
            DeploymentTargetAdmissionSupport.AdmitForWorkload(target) is DeploymentTargetWorkloadAdmissionError
                unavailable)
            return new DeploymentTargetPlanningUnavailable(unavailable);

        var lookup = target.ToLookupDto();
        if (!DeploymentTargetAdmissionSupport.HasRequiredCapabilities(
                lookup,
                request.RequiredCapabilities,
                request.RequiredNetworkSource))
            return new DeploymentTargetPlanningUnavailable(
                new DeploymentTargetRequiredCapabilitiesUnavailable(lookup.Id, request.RequiredCapabilities));

        return new DeploymentTargetPlanningSnapshot(request with { DeploymentTargetId = lookup.Id }, lookup);
    }

    public async Task<FenceDeploymentTargetPlanningSnapshotOutcome> FenceAsync(
        DeploymentTargetPlanningSnapshot request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var read = await ReadAsync(request.Request, session, ct);
        if (read is not DeploymentTargetPlanningSnapshot current || current.Target.Id != request.Target.Id ||
            current.Target.Revision != request.Target.Revision || current.Target.WorkloadConfiguration.Revision !=
            request.Target.WorkloadConfiguration.Revision)
            return new DeploymentTargetPlanningFenceRejected();

        if (request.Request.AlreadyRuns)
        {
            var written = await targets.UpdateOneAsync(
                session,
                DeploymentTargetFilters.AtWorkloadConfiguration(
                    current.Target.Id,
                    current.Target.WorkloadConfiguration.Revision),
                Builders<DeploymentTarget>.Update.Inc(target => target.ReferenceFence, 1),
                cancellationToken: ct);
            return written.ModifiedCount == 1
                ? new DeploymentTargetPlanningFenced()
                : new DeploymentTargetPlanningFenceRejected();
        }

        var result = await fence(
            [
                new DeploymentTargetWorkloadConfigurationFenceRequest(
                    current.Target.Id,
                    current.Target.WorkloadConfiguration.Revision),
            ],
            session,
            ct);
        return result is DeploymentTargetWorkloadConfigurationsFenced
            ? new DeploymentTargetPlanningFenced()
            : new DeploymentTargetPlanningFenceRejected();
    }

    private static void RequireTransaction(IClientSessionHandle session)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("Planning snapshots require an active transaction.");
    }
}
