// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;

namespace Pole.Features.Functions.Application.Commands;

/// <summary>
///     What a command did. A prepared app has no revision yet: null and 0. Only the repeated deletion of an app whose
///     placement is already gone has no placement.
/// </summary>
public sealed record FunctionAppSaved(
    string FunctionAppId,
    string? RevisionId,
    int RevisionNumber,
    PlacementSummaryDto? Placement
);

public enum FunctionReference
{
    IsolationScope,
    ComputeProfile,
}

public sealed record FunctionReferenceUnavailable(
    FunctionReference Reference,
    string Name
);

public sealed record FunctionAppNameNotFound(
    string Name
);

public sealed record FunctionAppNameTaken(
    string Name
);

public sealed record FunctionRouteTaken(
    string FunctionRoute
);

/// <summary>The app is not at a version that the caller expects.</summary>
public sealed record FunctionAppVersionChanged(
    string FunctionAppId
);

public sealed record FunctionAppIsDeleting(
    string FunctionAppId
);

public sealed record FunctionAppConnectionsNotConfirmed(
    string FunctionAppId
);

public union FunctionCommandError(
    FunctionAppNameNotFound,
    FunctionAppNameTaken,
    FunctionRouteTaken,
    FunctionReferenceUnavailable,
    FunctionSecretReferenceRejected,
    DeploymentTargetNewWorkloadAdmissionError,
    ComputeProfileResolutionError,
    ResourceRegistrationMutationError,
    CreateResourceDeploymentError,
    ResourceDeploymentMutationError,
    FunctionAppVersionChanged,
    FunctionAppRevisionChanged,
    FunctionAppHasPendingRevision,
    FunctionAppIsDeleting,
    FunctionAppConfigurationUnavailable,
    FunctionAppResourceDeploymentMissing,
    FunctionAppGitOwnedConfiguration,
    FunctionAppConnectionsNotConfirmed,
    FunctionSecretBindingRemovalRequired,
    FunctionAppDeletionChanged,
    QuotaExecutionError,
    ActorDeclined);

public union FunctionCommandOutcome(FunctionAppSaved, FunctionCommandError);
