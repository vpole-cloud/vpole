// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Domains.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;

namespace Pole.Features.WebServices.Application.Commands;

/// <summary>The service after the command. The placement is null only when a repeated deletion no longer finds one.</summary>
public sealed record WebServiceSaved(
    string WebServiceId,
    long ActiveRevision,
    PlacementSummaryDto? Placement
);

/// <summary>What a command names and only its handler can look up.</summary>
public enum WebServiceReference
{
    IsolationScope,
    ComputeProfile,
}

public sealed record WebServiceReferenceUnavailable(
    WebServiceReference Reference,
    string Name
);

/// <summary>The configuration is not the version that the caller saw.</summary>
public sealed record WebServiceVersionChanged(
    string WebServiceId
);

/// <summary>Another writer was faster. The version that the caller saw can still be the current one.</summary>
public sealed record WebServiceChangedMeanwhile(
    string WebServiceId
);

public sealed record WebServiceIsDeleting(
    string WebServiceId
);

/// <summary>The service cannot have the image, or the lack of one, that the command asks for.</summary>
public enum WebServiceImageMismatch
{
    /// <summary>The service runs an image of its own, so the command must name one.</summary>
    ImageRequired,

    /// <summary>A build delivers the image, so the command must not name one.</summary>
    ImageComesFromBuild,
}

public sealed record WebServiceImageMismatched(
    string WebServiceId,
    WebServiceImageMismatch Reason
);

/// <summary>
///     The command left out the name of a connection that the service does not use in this way. The answer says no more,
///     so it does not tell whether the service uses a connection that the caller may not see.
/// </summary>
public sealed record WebServiceConnectionNameRequired(
    string EnvironmentVariable
);

/// <summary>
///     The command left out its connections, which keeps those of the service, and they do not fit its new environment.
/// </summary>
/// <param name="EnvironmentVariable">
///     The new variable whose name a kept connection already uses. Null when there are too many references together.
/// </param>
public sealed record WebServiceKeptConnectionConflict(
    string? EnvironmentVariable
);

/// <summary>The deletion removes other connections than the caller confirmed.</summary>
public sealed record WebServiceConnectionsNotConfirmed(
    string WebServiceId
);

public union WebServiceCommandError(
    WebServiceNameNotFound,
    WebServiceNameAlreadyExists,
    WebServiceReferenceUnavailable,
    ResourceGroupOwnershipError,
    WebServiceIsDeleting,
    WebServiceUpdateUnavailable,
    WebServiceHasNoActiveDeployments,
    WebServiceVersionChanged,
    WebServiceChangedMeanwhile,
    WebServiceImageMismatched,
    WebServiceConnectionNameRequired,
    WebServiceKeptConnectionConflict,
    WebServiceConnectionsNotConfirmed,
    WebServiceConnectionConflict,
    WebServiceDependencyUnavailable,
    WebServiceUpdateConflict,
    WebServiceHostnameAttachmentRemovalRequired,
    SourceBuildWebServiceHasActiveJobs,
    DeploymentTargetNewWorkloadAdmissionError,
    DeploymentTargetPublicIngressAdmissionError,
    ComputeProfileResolutionError,
    GeneratedDomainZoneError,
    GeneratedHostnameBindingError,
    ResourceRegistrationMutationError,
    CreateResourceDeploymentError,
    ResourceDeploymentMutationError,
    AdvanceResourceDeploymentRevisionError,
    QuotaExecutionError,
    ActorDeclined);

public union WebServiceCommandOutcome(WebServiceSaved, WebServiceCommandError);

internal static class WebServiceCommandOutcomes
{
    /// <summary>
    ///     Whether another writer was faster, so the command should read everything again. A finished build or a hostname
    ///     does not move the version that the caller saw, and must not refuse them.
    /// </summary>
    public static bool LostRace(this WebServiceCommandOutcome outcome) => outcome.Value is WebServiceCommandError
    {
        Value: WebServiceChangedMeanwhile or ResourceDeploymentMutationError { Value: ResourceDeploymentChanged }
        or AdvanceResourceDeploymentRevisionError { Value: ResourceDeploymentRevisionConflict }
        or WebServiceUpdateConflict { Reason: WebServiceUpdateConflictReason.ExpectedRevisionConflict },
    };
}
