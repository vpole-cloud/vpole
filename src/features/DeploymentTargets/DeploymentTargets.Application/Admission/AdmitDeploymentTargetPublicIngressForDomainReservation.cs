// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Application.Mongo;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;

namespace Pole.Features.DeploymentTargets.Application.Admission;

internal sealed class MongoAdmitDeploymentTargetPublicIngressForDomainReservation(
    AdmitDeploymentTargetForWorkload admitDeploymentTargetForWorkload,
    IMongoCollection<DeploymentTarget> deploymentTargets
)
{
    public async Task<AdmitDeploymentTargetPublicIngressForDomainReservationOutcome> InvokeAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        if (await deploymentTargets.FindOnlyAsync(cancellationToken) is not { } only)
            return new DeploymentTargetDomainReservationAdmissionError(new NoDeploymentTargetAcceptsWorkloads());

        var admitted = await admitDeploymentTargetForWorkload(only.Id, cancellationToken);
        if (admitted is DeploymentTargetWorkloadAdmissionError admissionError)
            return admissionError switch
            {
                DeploymentTargetNotFound error => new DeploymentTargetDomainReservationAdmissionError(error),
                DeploymentTargetDisabled error => new DeploymentTargetDomainReservationAdmissionError(error),
                DeploymentTargetDeletionRequested error => new DeploymentTargetDomainReservationAdmissionError(error),
                DeploymentTargetNewWorkloadsDisabled error =>
                    new DeploymentTargetDomainReservationAdmissionError(error),
            };
        var target = (DeploymentTargetLookupDto)admitted.Value;

        return DeploymentTargetAdmissionSupport.HasRequiredCapabilities(
            target,
            DeploymentTargetRequiredCapabilities.PublicIngress)
            ? DeploymentTargetAdmissionSupport.ToPublicIngressDto(target)
            : new DeploymentTargetDomainReservationAdmissionError(
                new DeploymentTargetPublicIngressUnavailable(target.Id));
    }
}
