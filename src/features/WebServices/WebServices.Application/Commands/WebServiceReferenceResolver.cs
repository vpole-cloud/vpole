// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Workloads;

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
    GetResourceGroupOwnership loadGroup,
    ResolveNamedIsolationScope resolveScope,
    AdmitDeploymentTargetForNewWorkload admitTarget,
    ChooseComputeProfile chooseCompute,
    ChangeComputeProfile changeCompute
)
{
    public async Task<ResolveWebServiceReferencesOutcome> ResolveAsync(
        string tenantId,
        string resourceGroupId,
        WebServicePlacementSpec placement,
        CancellationToken cancellationToken)
    {
        var loaded = await loadGroup(tenantId, resourceGroupId, cancellationToken);
        if (loaded is ResourceGroupOwnershipError groupError)
            return new WebServiceCommandError(groupError);

        var scopeId = ((ResourceGroupOwnership)loaded.Value).DefaultIsolationScopeId;
        if (placement.IsolationScope is { } scopeName)
        {
            if (!ResourceTechnicalName.IsValid(scopeName) || await resolveScope(
                    new NamedIsolationScopeRequest(tenantId, resourceGroupId, scopeName),
                    cancellationToken) is not IsolationScopePlanningSnapshot scope)
                return Unavailable(WebServiceReference.IsolationScope, scopeName);
            scopeId = scope.IsolationScopeId;
        }

        return await SelectAsync(
            new WebServiceReferenceIds(
                tenantId,
                resourceGroupId,
                scopeId,
                null,
                ChooseCompute(null, placement.ComputeProfile)),
            cancellationToken);
    }

    public Task<ResolveWebServiceReferencesOutcome> ResolveAcceptedAsync(
        string tenantId,
        AcceptedWebServiceReferences accepted,
        CancellationToken cancellationToken) => SelectAsync(
        new WebServiceReferenceIds(
            tenantId,
            accepted.ResourceGroupId,
            accepted.IsolationScopeId,
            accepted.DeploymentTargetId,
            new AcceptedComputeProfile(accepted.ComputeProfileId)),
        cancellationToken);

    /// <summary>
    ///     Finishes the target before it looks at the profile. Otherwise a refused target would tell whether the named
    ///     profile exists.
    /// </summary>
    private async Task<ResolveWebServiceReferencesOutcome> SelectAsync(
        WebServiceReferenceIds ids,
        CancellationToken cancellationToken)
    {
        var admitted = await admitTarget(
            new DeploymentTargetAdmissionRequest(
                ids.TenantId,
                WebServiceResourceDeployment.ResourceType,
                ids.IsolationScopeId,
                ids.DeploymentTargetId,
                DeploymentTargetRequiredCapabilities.None),
            cancellationToken);
        if (admitted is DeploymentTargetNewWorkloadAdmissionError targetError)
            return new WebServiceCommandError(targetError);
        var target = (DeploymentTargetLookupDto)admitted.Value;

        return await chooseCompute(
                new ChooseComputeProfileRequest(
                    ids.Compute,
                    target.Id,
                    ids.TenantId,
                    WebServiceResourceDeployment.ResourceType),
                cancellationToken) switch
            {
                ResolvedComputeProfile compute => new SelectedWebServiceReferences(
                    ids.ResourceGroupId,
                    ids.IsolationScopeId,
                    target,
                    compute),
                NamedComputeProfileUnavailable unavailable => Unavailable(
                    WebServiceReference.ComputeProfile,
                    unavailable.TechnicalName),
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
                NamedComputeProfileUnavailable unavailable => Unavailable(
                    WebServiceReference.ComputeProfile,
                    unavailable.TechnicalName),
                ComputeProfileResolutionError error => new WebServiceCommandError(error),
            };
    }

    /// <summary>An accepted ID wins over a name.</summary>
    private static ComputeProfileChoice ChooseCompute(string? acceptedId, string? name) => (acceptedId, name) switch
    {
        ({ } id, _) => new AcceptedComputeProfile(id),
        (null, { } technicalName) => new NamedComputeProfile(technicalName),
        (null, null) => new DefaultComputeProfile(),
    };

    private static WebServiceCommandError Unavailable(WebServiceReference reference, string name) =>
        new(new WebServiceReferenceUnavailable(reference, name));

    private sealed record WebServiceReferenceIds(
        string TenantId,
        string ResourceGroupId,
        string IsolationScopeId,
        string? DeploymentTargetId,
        ComputeProfileChoice Compute
    );
}
