// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.DeploymentTargets.Application.Common;

public sealed record DeploymentTargetRevisionConflict(
    string DeploymentTargetId
);

public sealed record DeploymentTargetDeletionRejected(
    string DeploymentTargetId
);

public sealed record DefaultDeploymentTargetDeletionRejected(
    string DeploymentTargetId
);

public sealed record DeploymentTargetHasDurableReferences(
    string DeploymentTargetId
);

public sealed record DeploymentTargetPublicBaseDomainReferenced(
    string DeploymentTargetId
);

public sealed record DeploymentTargetPublicBaseDomainConflict(
    string DeploymentTargetId
);

/// <summary>An installation manages one cluster, and another one cannot replace it.</summary>
public sealed record ClusterAlreadyConnected;

public sealed record DeploymentTargetConnectionRejected(
    IReadOnlyDictionary<string, string[]> Errors
);

public sealed record DeploymentTargetCredentialRewrapConflict;
