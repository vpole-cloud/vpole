// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Domains.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Commands;

internal union WebServiceIngressOutcome(ResourceDeploymentIngressChange, WebServiceCommandError);

internal union OpenWebServiceOutcome(ResourceDeploymentIngressConfiguration, WebServiceCommandError);

/// <summary>
///     Turns the exposure of a service into the ingress settings of its placement. A public service keeps the settings
///     that it became public with, because its hostnames and certificates belong to them; a private one has none.
/// </summary>
internal sealed class WebServicePublicAccess(
    AdmitDeploymentTargetPublicIngressForNewWorkload admitTarget,
    GetOrCreateGeneratedDomainZones getOrCreateZones,
    LoadHostnameBindingsForDeploymentInTransaction loadHostnames,
    CreateGeneratedHostnameBindings createHostnames
)
{
    /// <summary>Whether the change opens the service, which is checked like a new workload.</summary>
    public static bool Opens(WebServiceExposureMode mode, ResourceDeploymentPlanningItem placement) =>
        mode is WebServiceExposureMode.Public && placement.Ingress is null;

    public async Task<DeploymentTargetPublicIngressAdmissionResult> AdmitAsync(
        string tenantId,
        string isolationScopeId,
        string deploymentTargetId,
        CancellationToken cancellationToken) => await admitTarget(
        new DeploymentTargetAdmissionRequest(
            tenantId,
            WebServiceResourceDeployment.ResourceType,
            isolationScopeId,
            deploymentTargetId,
            DeploymentTargetRequiredCapabilities.PublicIngress),
        cancellationToken);

    /// <param name="service">The service with its new exposure.</param>
    /// <param name="placement">The placement before the change.</param>
    /// <param name="admitted">The answer of <see cref="AdmitAsync" />, when the change opens the service.</param>
    /// <param name="session">The transaction of the change.</param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    public async Task<WebServiceIngressOutcome> ChangeAsync(
        WebService service,
        ResourceDeploymentPlanningItem placement,
        DeploymentTargetPublicIngressDto? admitted,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (!Opens(service.Exposure.Mode, placement))
            return service.Exposure.Mode is WebServiceExposureMode.Private && placement.Ingress is not null
                ? new ClearIngress()
                : new PreserveIngress();

        var target = admitted ?? throw new InvalidOperationException("A service opens only on an admitted target.");
        return await OpenAsync(service, placement.DeploymentId, target, session, cancellationToken) switch
        {
            ResourceDeploymentIngressConfiguration ingress => new ReplaceIngress(ingress),
            WebServiceCommandError error => error,
        };
    }

    /// <summary>Reserves the public address of a placement and returns the settings that it stores.</summary>
    public async Task<OpenWebServiceOutcome> OpenAsync(
        WebService service,
        string deploymentId,
        DeploymentTargetPublicIngressDto target,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var zones = await getOrCreateZones(
            [
                new GetOrCreateGeneratedZoneRequest(
                    service.TenantId,
                    target.DeploymentTargetId,
                    target.PublicBaseDomain,
                    target.WorkloadConfigurationRevision),
            ],
            session,
            cancellationToken);
        if (zones is GeneratedDomainZoneError zoneError)
            return new WebServiceCommandError(zoneError);
        var zone = ((IReadOnlyList<TenantDomainZoneSnapshot>)zones.Value).Single();

        // A service that was public before keeps its generated hostname until its private rollout is confirmed.
        var hostnames = await loadHostnames(
            new LoadHostnameBindingsForDeploymentInTransactionRequest(
                service.TenantId,
                WebServiceResourceDeployment.ResourceType,
                service.Id,
                deploymentId),
            session,
            cancellationToken);
        if (hostnames.SingleOrDefault(item => item.Kind == HostnameBindingKinds.Generated) is not { } generated)
        {
            var created = await createHostnames(
                [
                    new CreateGeneratedHostnameBindingRequest(
                        service.TenantId,
                        zone.Id,
                        target.DeploymentTargetId,
                        WebServiceResourceDeployment.ResourceType,
                        service.Id,
                        deploymentId,
                        service.Exposure.GeneratedHostnameLabel(service.Id)),
                ],
                session,
                cancellationToken);
            if (created is GeneratedHostnameBindingError hostnameError)
                return new WebServiceCommandError(hostnameError);
            generated = ((IReadOnlyList<HostnameBindingSnapshot>)created.Value).Single();
            hostnames = [.. hostnames, generated];
        }

        // The cluster got another public domain meanwhile, and the old hostname is not released yet.
        if (generated.TenantDomainZoneId != zone.Id)
            return new WebServiceCommandError(
                new DeploymentTargetPublicIngressAdmissionError(
                    new DeploymentTargetPublicIngressUnavailable(target.DeploymentTargetId)));

        return ResourceDeploymentIngressConfiguration.Create(
            target.IngressClassName,
            target.ClusterIssuerName,
            target.PublicBaseDomain,
            hostnames.Select(item => item.Hostname).Distinct().Order(StringComparer.Ordinal));
    }
}
