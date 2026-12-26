// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Mongo;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;

namespace Pole.Features.DeploymentTargets.Application.Admission;

internal sealed class MongoAdmitDeploymentTargetPublicIngressForNewWorkload(
    AdmitDeploymentTargetForWorkload admitDeploymentTargetForWorkload,
    IMongoCollection<DeploymentTarget> deploymentTargets
)
{
    public async Task<DeploymentTargetPublicIngressAdmissionResult> InvokeAsync(
        DeploymentTargetAdmissionRequest request,
        CancellationToken cancellationToken = default)
    {
        if ((request.ExplicitDeploymentTargetId ?? (await deploymentTargets.FindOnlyAsync(cancellationToken))?.Id) is
            not { } targetId)
            return new NoDeploymentTargetAcceptsPublicWorkloads();

        var resolved = await admitDeploymentTargetForWorkload(targetId, cancellationToken);
        if (resolved is DeploymentTargetWorkloadAdmissionError admissionError)
            return admissionError switch
            {
                DeploymentTargetNotFound error => error,
                DeploymentTargetDisabled error => error,
                DeploymentTargetDeletionRequested error => error,
                DeploymentTargetNewWorkloadsDisabled error => error,
            };
        var target = (DeploymentTargetLookupDto)resolved.Value;

        return DeploymentTargetAdmissionSupport.HasRequiredCapabilities(
            target,
            DeploymentTargetRequiredCapabilities.PublicIngress)
            ? DeploymentTargetAdmissionSupport.ToPublicIngressDto(target)
            : new DeploymentTargetPublicIngressUnavailable(target.Id);
    }
}
