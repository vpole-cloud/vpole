// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Mongo;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;

namespace Pole.Features.DeploymentTargets.Application.Admission;

internal sealed class MongoDomainReservationTargetPlanning(
    IMongoCollection<DeploymentTarget> targets
)
{
    public async Task<ResolveNamedDeploymentTargetOutcome> ResolveNameAsync(
        NamedDomainReservationTargetRequest request,
        CancellationToken cancellationToken)
    {
        // Targets are platform-shared. Reservation admission has no workload type or isolation scope.
        // Tenant authorization remains with the request boundary and GitOps execution authority.
        var candidates = await targets.Find(DeploymentTargetFilters.ByTechnicalName(request.TechnicalName))
            .Limit(2)
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0)
            return new NamedDeploymentTargetUnavailable(request.TechnicalName);

        if (candidates.Count != 1)
            return new NamedDeploymentTargetAmbiguous(request.TechnicalName);

        var target = candidates[0].ToLookupDto();
        return (request.AlreadyReserved ||
                DeploymentTargetAdmissionSupport.AdmitForWorkload(candidates[0]) is DeploymentTargetLookupDto) &&
            DeploymentTargetAdmissionSupport.HasRequiredCapabilities(
                target,
                DeploymentTargetRequiredCapabilities.PublicIngress)
                ? target
                : new NamedDeploymentTargetUnavailable(request.TechnicalName);
    }

    public async Task<ResolveDomainReservationTargetPlanningSnapshotOutcome> ReadAsync(
        DomainReservationTargetPlanningRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        RequireTransaction(session);
        var target = await targets.Find(session, DeploymentTargetFilters.ById(request.DeploymentTargetId))
            .FirstOrDefaultAsync(cancellationToken);
        if (target is null)
            return Unavailable(new DeploymentTargetNotFound(request.DeploymentTargetId));

        if (!request.AlreadyReserved && DeploymentTargetAdmissionSupport.AdmitForWorkload(target) is
                DeploymentTargetWorkloadAdmissionError error)
            return error switch
            {
                DeploymentTargetNotFound missing => Unavailable(missing),
                DeploymentTargetDisabled disabled => Unavailable(disabled),
                DeploymentTargetDeletionRequested deleting => Unavailable(deleting),
                DeploymentTargetNewWorkloadsDisabled disabled => Unavailable(disabled),
            };

        var lookup = target.ToLookupDto();
        return DeploymentTargetAdmissionSupport.HasRequiredCapabilities(
            lookup,
            DeploymentTargetRequiredCapabilities.PublicIngress)
            ? new DomainReservationTargetPlanningSnapshot(
                request,
                target.Revision,
                DeploymentTargetAdmissionSupport.ToPublicIngressDto(lookup))
            : Unavailable(new DeploymentTargetPublicIngressUnavailable(target.Id));
    }

    public async Task<FenceDomainReservationTargetPlanningSnapshotOutcome> FenceAsync(
        DomainReservationTargetPlanningSnapshot request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var read = await ReadAsync(request.Request, session, cancellationToken);
        if (read is not DomainReservationTargetPlanningSnapshot current ||
            current.TargetRevision != request.TargetRevision || current.PublicIngress.WorkloadConfigurationRevision !=
            request.PublicIngress.WorkloadConfigurationRevision)
            return new DomainReservationTargetPlanningChanged();

        var filter = DeploymentTargetFilters.AtDomainReservationPlanningVersion(request);
        var written = await targets.UpdateOneAsync(
            session,
            filter,
            Builders<DeploymentTarget>.Update.Inc(item => item.ReferenceFence, 1),
            cancellationToken: cancellationToken);
        return written.ModifiedCount == 1
            ? new DomainReservationTargetPlanningFenced()
            : new DomainReservationTargetPlanningChanged();
    }

    private static DomainReservationTargetPlanningUnavailable Unavailable(
        DeploymentTargetDomainReservationAdmissionError error) => new(error);

    private static void RequireTransaction(IClientSessionHandle session)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("Domain reservation planning requires an active transaction.");
    }
}
