// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Changes;

/// <summary>
///     Whether the state of the service and the release allows a rollback, and otherwise the first reason why not.
/// </summary>
public enum WebServiceRollbackAvailability
{
    Available,

    /// <summary>The service is not active, for example while it is being deleted.</summary>
    ServiceNotActive,

    /// <summary>It is the newest release, so there is nothing to go back to.</summary>
    CurrentRelease,

    /// <summary>A repository manages the service, so its configuration changes only there.</summary>
    ManagedByGit,

    /// <summary>Only a release that Kubernetes took can be restored.</summary>
    ReleaseNotSucceeded,

    /// <summary>The image of the service or of the release comes from a source build.</summary>
    BuiltFromSource,

    /// <summary>The service is public, and the release has no port that public traffic can reach.</summary>
    NoPublicPort,
}

internal static class WebServiceRollback
{
    /// <summary>
    ///     The same rules as the rollback command, which checks them again. Only the command also checks what the restored
    ///     configuration needs at that moment, such as quota, connections and secrets.
    /// </summary>
    public static WebServiceRollbackAvailability Check(
        WebService service,
        WebServiceRelease release,
        bool managedByGit)
    {
        if (service.Lifecycle is not ActiveWebServiceLifecycle)
            return WebServiceRollbackAvailability.ServiceNotActive;
        if (release.ResourceRevision >= service.ActiveRevision)
            return WebServiceRollbackAvailability.CurrentRelease;
        if (managedByGit)
            return WebServiceRollbackAvailability.ManagedByGit;
        if (release.Outcome is not WebServiceReleaseOutcome.Succeeded)
            return WebServiceRollbackAvailability.ReleaseNotSucceeded;
        if (service.Spec.Image is not ImageInfo || release.Spec.Image is not ImageInfo)
            return WebServiceRollbackAvailability.BuiltFromSource;
        return service.Exposure.Mode is WebServiceExposureMode.Public &&
            !CreateWebServiceRequestBodyValidator.HasPublicIngressTarget(release.Spec.ToDto().Config.PortMappings)
                ? WebServiceRollbackAvailability.NoPublicPort
                : WebServiceRollbackAvailability.Available;
    }
}
