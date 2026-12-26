// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Mongo;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;

namespace Pole.Features.DeploymentTargets.Application.Admission;

internal sealed class MongoResolveOnlyDeploymentTarget(
    IMongoCollection<DeploymentTarget> targets,
    AdmitDeploymentTargetForNewWorkload admit
)
{
    public async Task<DeploymentTargetLookupDto?> InvokeAsync(
        OnlyDeploymentTargetRequest request,
        CancellationToken ct = default)
    {
        if (await targets.FindOnlyAsync(ct) is not { } only)
            return null;
        if (request.AlreadyRuns)
            return only.ToLookupDto();

        // The target is platform-shared. Tenant/resource context still goes through the owning admission contract.
        return await admit(
            new DeploymentTargetAdmissionRequest(
                request.TenantId,
                request.ResourceType,
                null,
                only.Id,
                DeploymentTargetRequiredCapabilities.None),
            ct) is DeploymentTargetLookupDto target
            ? target
            : null;
    }
}
