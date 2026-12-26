// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.DeploymentTargets.Application.Mongo;

internal static class DeploymentTargetIndexes
{
    public const string OnlyTarget = "UX_DeploymentTargets_OnlyTarget";
    public const string TechnicalName = "UX_DeploymentTargets_TechnicalName";
    public const string ClusterIdentity = "UX_DeploymentTargets_ClusterIdentity";
    public const string ActivePublicBaseDomain = "UX_DeploymentTargets_Active_PublicBaseDomain";
    public const string WorkloadAdmissionDisplayName = "IX_DeploymentTargets_WorkloadAdmission_DisplayName";
    public const string DefaultDeploymentTarget = "UX_DeploymentTargetSettings_DefaultDeploymentTargetId";
}
