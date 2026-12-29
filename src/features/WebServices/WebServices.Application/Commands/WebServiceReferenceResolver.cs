// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Common;

namespace Pole.Features.WebServices.Application.Commands;

/// <summary>What a new service will use. Its placement repeats the checks and locks these values when it is created.</summary>
internal sealed record SelectedWebServiceReferences(
    string ResourceGroupId,
    string IsolationScopeId,
    DeploymentTargetLookupDto Target,
    ResolvedComputeProfile Compute
);

internal union ResolveWebServiceReferencesOutcome(SelectedWebServiceReferences, WebServiceCommandError);

/// <summary>The compute profile of an existing service: by accepted ID, by name, or the current one.</summary>
internal sealed record WebServiceComputeSelection(
    string TenantId,
    string? Name,
    string? AcceptedId,
    ResourceDeploymentPlanningItem Current
);

internal union SelectWebServiceComputeOutcome(ResourceDeploymentComputeConfiguration, WebServiceCommandError);

/// <summary>
///     Turns the names or accepted IDs of a command into what the service will use. The owners of the references answer
///     for a name; this class sets the order and turns their answers into those of a web service command.
/// </summary>
internal sealed class WebServiceReferenceResolver(
    AdmitDeploymentTargetForNewWorkload admitTarget,
    ChooseComputeProfile chooseCompute,
    ChangeComputeProfile changeCompute
)
{
    public async Task<ResolveWebServiceReferencesOutcome> ResolveAcceptedAsync(
        string tenantId,
        AcceptedWebServiceReferences accepted,
        CancellationToken cancellationToken)
    {
        var admitted = await admitTarget(
            new DeploymentTargetAdmissionRequest(
                tenantId,
                WebServiceResourceDeployment.ResourceType,
                accepted.IsolationScopeId,
                accepted.DeploymentTargetId,
                DeploymentTargetRequiredCapabilities.None),
            cancellationToken);
        if (admitted is DeploymentTargetNewWorkloadAdmissionError targetError)
            return new WebServiceCommandError(targetError);
        var target = (DeploymentTargetLookupDto)admitted.Value;

        return await chooseCompute(
                new ChooseComputeProfileRequest(
                    new AcceptedComputeProfile(accepted.ComputeProfileId),
                    target.Id,
                    tenantId,
                    WebServiceResourceDeployment.ResourceType),
                cancellationToken) switch
            {
                ResolvedComputeProfile compute => new SelectedWebServiceReferences(
                    accepted.ResourceGroupId,
                    accepted.IsolationScopeId,
                    target,
                    compute),
                NamedComputeProfileUnavailable unavailable => Unavailable(unavailable.TechnicalName),
                ComputeProfileResolutionError error => new WebServiceCommandError(error),
            };
    }

    /// <summary>A placement keeps the values of the profile it already uses, even when that profile is closed now.</summary>
    public async Task<SelectWebServiceComputeOutcome> SelectComputeAsync(
        WebServiceComputeSelection selection,
        CancellationToken cancellationToken)
    {
        var current = selection.Current;
        return await changeCompute(
                current.Compute.ComputeProfileId,
                new ChooseComputeProfileRequest(
                    ChooseCompute(selection.AcceptedId, selection.Name),
                    current.DeploymentTargetId,
                    selection.TenantId,
                    WebServiceResourceDeployment.ResourceType),
                cancellationToken) switch
            {
                ComputeProfileKept => current.Compute,
                ResolvedComputeProfile compute => compute.ToResourceDeploymentConfiguration(),
                NamedComputeProfileUnavailable unavailable => Unavailable(unavailable.TechnicalName),
                ComputeProfileResolutionError error => new WebServiceCommandError(error),
            };
    }

    /// <summary>An accepted ID wins over a name. Without both, a service keeps its profile.</summary>
    private static ComputeProfileChoice ChooseCompute(string? acceptedId, string? name) => (acceptedId, name) switch
    {
        ({ } id, _) => new AcceptedComputeProfile(id),
        (null, { } technicalName) => new NamedComputeProfile(technicalName),
        (null, null) => new DefaultComputeProfile(),
    };

    private static WebServiceCommandError Unavailable(string name) => new(
        new WebServiceReferenceUnavailable(WebServiceReference.ComputeProfile, name));
}
